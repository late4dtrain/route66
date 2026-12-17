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

    public async Task InitializeAsync(string sql, CancellationToken token, Action<DbConnection>? initialized = null)
    {
        await using var connection = await OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
        initialized?.Invoke(connection);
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
            if (!await TryReserveAsync(transaction, sql, owner, id, token))
            {
                return null;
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

    // Use the same lock, insert and row-count checks whether the caller or Route66 owns the transaction.
    public static async Task<bool> TryReserveAsync(DbTransaction transaction, string sql, string owner, string id, CancellationToken token)
    {
        await using var command = Command(transaction, sql, owner, id);
        return await ReceiptDialect.AffectedAsync(command, token) switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidOperationException("Expected to reserve exactly one receipt.")
        };
    }

    public static DbConnection ActiveConnection(DbTransaction transaction)
    {
        // Some drivers keep Connection populated after rollback. Reading IsolationLevel also
        // verifies that this particular transaction is current before issuing any SQL.
        try
        {
            _ = transaction.IsolationLevel;
            return transaction.Connection is { State: ConnectionState.Open } connection
                ? connection : throw new InvalidOperationException("An active transaction is required.");
        }
        catch (ObjectDisposedException error)
        {
            throw new InvalidOperationException("An active transaction is required.", error);
        }
    }

    public static DbCommand Command(DbTransaction transaction, string sql, string owner, string id, string? lease = null)
    {
        var command = Command(ActiveConnection(transaction), sql, owner, id, lease);
        command.Transaction = transaction;
        return command;
    }

    public static DateTimeOffset? Instant(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(ordinal));

    public async Task<Diagnostics.WorkSample> ReadExpiredAsync(string sql, string owner, TimeSpan retention, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = Command(connection, sql, owner);
        AddDuration(command, retention);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new InvalidOperationException("Missing receipt aggregate.");
        return new Diagnostics.WorkSample { Expired = reader.GetInt64(0), OldestExpired = Instant(reader, 1) };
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
    private readonly bool _ownsTransaction;

    protected ReceiptSession(string owner, string id, DbConnection connection, DbTransaction transaction, bool ownsTransaction = true)
    {
        _owner = owner;
        _id = id;
        _ownsTransaction = ownsTransaction;
        Connection = connection;
        Transaction = transaction;
    }

    public DbConnection Connection { get; }
    public DbTransaction Transaction { get; }

    protected async Task CompleteAsync(string sql, string? payload, CancellationToken token, Action<DbCommand>? configure = null)
    {
        await using var command = ReceiptDatabase.Command(Transaction, sql, _owner, _id);
        configure?.Invoke(command);
        if (payload is not null)
        {
            ReceiptDatabase.Add(command, "@payload", DbType.String, payload, ReceiptDialect.PayloadSize);
        }

        if (await ReceiptDialect.AffectedAsync(command, token) != 1)
        {
            throw new InvalidOperationException("The receipt is missing from the handler transaction.");
        }

        token.ThrowIfCancellationRequested();
        if (_ownsTransaction)
        {
            await Transaction.CommitAsync(token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_ownsTransaction)
        {
            return;
        }

        // Both providers roll back uncommitted work on transaction disposal.
        await using var closing = Connection;
        await Transaction.DisposeAsync();
    }
}
