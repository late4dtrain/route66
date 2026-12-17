using System.Data;
using System.Data.Common;

namespace Late4dTrain.Route66.Relational;

// Compiled with exactly one provider's ReceiptDialect. Statements and concurrency rules
// belong to the provider. This code owns only the ADO.NET operations and their lifetimes.
internal sealed class ReceiptDatabase
{
    private readonly Func<DbConnection> _factory;

    public ReceiptDatabase(Func<DbConnection> factory) =>
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));

    public async Task<DbConnection> OpenAsync(CancellationToken token) =>
        await ReceiptDialect.OpenAsync(_factory, token);

    public async Task InitializeAsync(string sql, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }

    public async Task<bool> ExistsAsync(string sql, string owner, string id, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = Command(connection, sql, owner, id);
        return await command.ExecuteScalarAsync(token) is not null;
    }

    public async Task<T?> ReserveAsync<T>(string sql, string owner, string id,
        Func<DbConnection, DbTransaction, T> createSession, CancellationToken token) where T : class
    {
        var connection = await OpenAsync(token);
        DbTransaction? transaction = null;
        T? session = null;
        try
        {
            transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            await using (var command = Command(connection, sql, owner, id))
            {
                command.Transaction = transaction;
                var affected = await ReceiptDialect.AffectedAsync(command, token);
                if (affected == 0)
                {
                    return null;
                }

                if (affected != 1)
                {
                    throw new InvalidOperationException("Expected to reserve exactly one receipt.");
                }
            }

            token.ThrowIfCancellationRequested();
            session = createSession(connection, transaction);
            return session;
        }
        finally
        {
            // A successful reservation transfers both resources to the handler. Duplicates,
            // cancellations and failures (including transaction startup) release them here.
            if (session is null)
            {
                await using var closing = connection;
                if (transaction is not null)
                {
                    await transaction.DisposeAsync();
                }
            }
        }
    }

    public async Task<int> PurgeAsync(string sql, string owner, TimeSpan retention, int maxCount, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (maxCount <= 0)
        {
            return 0;
        }

        await using var connection = await OpenAsync(token);
        await using var command = Command(connection, sql, owner);
        AddDuration(command, retention);
        Add(command, "@count", DbType.Int32, maxCount);
        return await ReceiptDialect.AffectedAsync(command, token);
    }

    public static DbCommand Command(DbConnection connection, string sql, string owner, string? id = null, string? lease = null)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        Add(command, "@owner", DbType.String, owner);
        if (id is not null)
        {
            Add(command, "@id", DbType.String, id);
        }

        if (lease is not null)
        {
            Add(command, "@lease", DbType.String, lease);
        }

        return command;
    }

    public static void AddDuration(DbCommand command, TimeSpan duration) =>
        Add(command, "@duration", DbType.Int64, (long)Math.Ceiling(duration.TotalMilliseconds));

    public static void Add(DbCommand command, string name, DbType type, object value, int size = 0)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Size = size;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}

internal abstract class ReceiptSession : IAsyncDisposable
{
    private readonly string _owner;
    private readonly string _id;

    protected ReceiptSession(string owner, string id, DbConnection connection, DbTransaction transaction)
    {
        _owner = owner;
        _id = id;
        Connection = connection;
        Transaction = transaction;
    }

    public DbConnection Connection { get; }
    public DbTransaction Transaction { get; }

    protected async Task CompleteAsync(string sql, string? payload, CancellationToken token)
    {
        await using var command = ReceiptDatabase.Command(Connection, sql, _owner, _id);
        command.Transaction = Transaction;
        if (payload is not null)
        {
            ReceiptDatabase.Add(command, "@payload", DbType.String, payload, ReceiptDialect.PayloadSize);
        }

        if (await ReceiptDialect.AffectedAsync(command, token) != 1)
        {
            throw new InvalidOperationException("The receipt is missing from the handler transaction.");
        }

        token.ThrowIfCancellationRequested();
        await Transaction.CommitAsync(token);
    }

    public async ValueTask DisposeAsync()
    {
        // Both providers roll back uncommitted work on transaction disposal.
        await using var closing = Connection;
        await Transaction.DisposeAsync();
    }
}
