using System.Data;
using System.Data.Common;
using Late4dTrain.Route66.Receiving;

namespace Late4dTrain.Route66.Inbox;

internal sealed class RelationalInboxStore : IInboxStore, ICommittedReceiptLookup
{
    private readonly Func<DbConnection> _factory;
    private readonly bool _postgres;
    private readonly RelationalInboxSql _sql;

    public RelationalInboxStore(Func<DbConnection> factory, bool postgres)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _postgres = postgres;
        _sql = new RelationalInboxSql(postgres);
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
        await using var command = connection.CreateCommand();
        command.CommandText = _sql.IsCommitted;
        Add(command, "@owner", DbType.String, owner);
        Add(command, "@id", DbType.String, id);
        return await command.ExecuteScalarAsync(token) is not null;
    }

    public async Task<IInboxTransaction?> BeginAsync(string owner, string id, CancellationToken token)
    {
        var connection = await OpenAsync(token);
        DbTransaction? transaction = null;
        Session? session = null;
        try
        {
            transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            if (await WriteReceiptAsync(connection, transaction, _sql.Reserve, owner, id, token) == 0)
            {
                return null;
            }

            session = new Session(this, owner, id, connection, transaction);
            return session;
        }
        finally
        {
            // Ownership transfers to the handler session only after a successful reservation.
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

    public async Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (maxCount <= 0)
        {
            return 0;
        }

        await using var connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = _sql.Purge;
        Add(command, "@owner", DbType.String, owner);
        Add(command, "@retention", DbType.Int64, (long)Math.Ceiling(retention.TotalMilliseconds));
        Add(command, "@count", DbType.Int32, maxCount);
        return await AffectedAsync(command, token);
    }

    private async Task<DbConnection> OpenAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var connection = _factory() ?? throw new InvalidOperationException("The inbox connection factory returned null.");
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

    private async Task<int> WriteReceiptAsync(DbConnection connection, DbTransaction transaction, string sql,
        string owner, string id, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        Add(command, "@owner", DbType.String, owner);
        Add(command, "@id", DbType.String, id);
        return await AffectedAsync(command, token);
    }

    private static void Add(DbCommand command, string name, DbType type, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private async Task<int> AffectedAsync(DbCommand command, CancellationToken token)
    {
        if (_postgres)
        {
            return await command.ExecuteNonQueryAsync(token);
        }

        // SQL Server can suppress the ExecuteNonQuery count with SET NOCOUNT ON.
        command.CommandText += "\nSELECT @@ROWCOUNT;";
        return (int)(await command.ExecuteScalarAsync(token))!;
    }

    private sealed class Session : IInboxTransaction, IInboxSession
    {
        private readonly RelationalInboxStore _store;
        private readonly string _owner;
        private readonly string _id;

        public Session(RelationalInboxStore store, string owner, string id, DbConnection connection, DbTransaction transaction)
        {
            _store = store;
            _owner = owner;
            _id = id;
            Connection = connection;
            Transaction = transaction;
        }

        public DbConnection Connection { get; }
        public DbTransaction Transaction { get; }

        public async Task CommitAsync(CancellationToken token)
        {
            if (await _store.WriteReceiptAsync(Connection, Transaction, _store._sql.Complete, _owner, _id, token) != 1)
            {
                throw new InvalidOperationException("The inbox receipt is missing from the handler transaction.");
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
