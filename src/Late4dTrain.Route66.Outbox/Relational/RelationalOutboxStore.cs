using System.Data;
using System.Data.Common;
using Late4dTrain.Route66.Receiving;

namespace Late4dTrain.Route66.Outbox;

internal sealed class RelationalOutboxStore : IOutboxStore, ICommittedReceiptLookup
{
    private readonly Func<DbConnection> _factory;
    private readonly bool _postgres;
    private readonly RelationalOutboxSql _sql;

    public RelationalOutboxStore(Func<DbConnection> factory, bool postgres)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _postgres = postgres;
        _sql = new RelationalOutboxSql(postgres);
    }

    public async Task InitializeAsync(CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = _sql.Initialize;
        await command.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }

    public async Task<bool> IsCommittedAsync(string owner, string id, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = Command(connection, _sql.IsCommitted, owner, id);
        return await command.ExecuteScalarAsync(token) is not null;
    }

    public async Task<IOutboxTransaction?> BeginAsync(string owner, string id, CancellationToken token)
    {
        var connection = await OpenAsync(token);
        DbTransaction? transaction = null;
        Session? session = null;
        try
        {
            transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            await using (var command = Command(connection, _sql.Reserve, owner, id))
            {
                command.Transaction = transaction;
                if (await AffectedAsync(command, token) == 0)
                {
                    return null;
                }
            }

            session = new Session(this, owner, id, connection, transaction);
            return session;
        }
        finally
        {
            // Transfer ownership only after a successful reservation. Duplicates and failures
            // must release both resources, including when starting the transaction failed.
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

    public async Task<OutboxBatch?> ClaimAsync(string owner, string? id, TimeSpan leaseDuration, CancellationToken token)
    {
        var leaseId = Guid.NewGuid().ToString("N");
        await using var connection = await OpenAsync(token);
        await using var command = Command(connection, _sql.Claim(id is not null), owner, id, leaseId);
        AddDuration(command, leaseDuration);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? new OutboxBatch(owner, reader.GetString(0), leaseId, reader.GetString(1), reader.GetInt32(2))
            : null;
    }

    public async Task<bool> AdvanceAsync(OutboxBatch batch, int nextIndex, bool completed, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = Command(connection, _sql.Advance(completed), batch.Owner, batch.Id, batch.LeaseId);
        Add(command, "@next", DbType.Int32, nextIndex);
        return await AffectedAsync(command, token) == 1;
    }

    public async Task DeferAsync(OutboxBatch batch, TimeSpan delay, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = Command(connection, _sql.Defer, batch.Owner, batch.Id, batch.LeaseId);
        AddDuration(command, delay);
        await command.ExecuteNonQueryAsync(token);
    }

    public async Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (maxCount <= 0)
        {
            return 0;
        }

        await using var connection = await OpenAsync(token);
        await using var command = Command(connection, _sql.Purge, owner);
        AddDuration(command, retention);
        Add(command, "@count", DbType.Int32, maxCount);
        return await AffectedAsync(command, token);
    }

    private async Task<DbConnection> OpenAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var connection = _factory() ?? throw new InvalidOperationException("The outbox connection factory returned null.");
        try
        {
            if (connection.State != ConnectionState.Open)
            {
                await connection.OpenAsync(token);
            }

            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static DbCommand Command(DbConnection connection, string sql, string owner, string? id = null, string? leaseId = null)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        Add(command, "@owner", DbType.String, owner);
        if (id is not null)
        {
            Add(command, "@id", DbType.String, id);
        }

        if (leaseId is not null)
        {
            Add(command, "@lease", DbType.String, leaseId);
        }

        return command;
    }

    private static void AddDuration(DbCommand command, TimeSpan duration)
    {
        Add(command, "@duration", DbType.Int64, (long)Math.Ceiling(duration.TotalMilliseconds));
    }

    private static void Add(DbCommand command, string name, DbType type, object value, int size = 0)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Size = size;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private async Task<int> AffectedAsync(DbCommand command, CancellationToken token)
    {
        if (_postgres)
        {
            return await command.ExecuteNonQueryAsync(token);
        }

        // SQL Server's ExecuteNonQuery count can be suppressed by SET NOCOUNT ON.
        command.CommandText += "\nSELECT @@ROWCOUNT;";
        return (int)(await command.ExecuteScalarAsync(token))!;
    }

    private sealed class Session : IOutboxTransaction, IOutboxSession
    {
        private readonly RelationalOutboxStore _store;
        private readonly string _owner;
        private readonly string _id;

        public Session(RelationalOutboxStore store, string owner, string id, DbConnection connection, DbTransaction transaction)
        {
            _store = store;
            _owner = owner;
            _id = id;
            Connection = connection;
            Transaction = transaction;
        }

        public DbConnection Connection { get; }
        public DbTransaction Transaction { get; }

        public async Task CommitAsync(string? payload, CancellationToken token)
        {
            await using var command = Command(Connection, _store._sql.Commit(payload is not null), _owner, _id);
            command.Transaction = Transaction;
            if (payload is not null)
            {
                // Bind nvarchar(max) explicitly for SQL Server batches over 4,000 characters.
                Add(command, "@payload", DbType.String, payload, _store._postgres ? 0 : -1);
            }

            if (await _store.AffectedAsync(command, token) != 1)
            {
                throw new InvalidOperationException("The outbox receipt is missing from the handler transaction.");
            }

            await Transaction.CommitAsync(token);
        }

        public async ValueTask DisposeAsync()
        {
            // Both SqlClient and Npgsql roll back an uncommitted transaction on disposal.
            await using var connection = Connection;
            await Transaction.DisposeAsync();
        }
    }
}
