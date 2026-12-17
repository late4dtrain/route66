using Late4dTrain.Route66.Execution;
using System.Data;
using System.Data.Common;
using Late4dTrain.Route66.Relational;

namespace Late4dTrain.Route66.Outbox.SqlServer;

/// <summary>SQL Server outbox receipts and enlisted writes on one connection per attempt.</summary>
public sealed class SqlServerOutboxStore : IOutboxStore, IOutboxReceiptLookup, IReservationDomain
{
    public object ReservationDomain { get; }

    private readonly ReceiptDatabase _database;
    private readonly string _initialize;
    private readonly string _lookup;
    private readonly string _reserve;
    private readonly string _complete;
    private readonly string _purge;
    private readonly string _commitBatch;
    private readonly string _claimNext;
    private readonly string _claimById;
    private readonly string _advance;
    private readonly string _finish;
    private readonly string _defer;

    public SqlServerOutboxStore(SqlServerOutboxStoreOptions options)
        : this(ReceiptDialect.CreateFactory((options ?? throw new ArgumentNullException(nameof(options))).ConnectionString),
            options.GetNames())
    { }

    public SqlServerOutboxStore(Func<DbConnection> factory, SqlServerOutboxStoreOptions? options = null)
        : this(factory, (options ?? new SqlServerOutboxStoreOptions()).GetNames())
    {
        if (options?.ConnectionString is not null)
        {
            throw new InvalidOperationException("A connection factory conflicts with Store:ConnectionString.");
        }
    }

    internal SqlServerOutboxStore(Func<DbConnection> factory, ReceiptDialect names)
    {
        _database = new ReceiptDatabase(factory);
        var table = names.Table;
        ReservationDomain = names.ReservationDomain;
        _initialize = CreateTableScript(names);
        _lookup = $@"SELECT 1 FROM {table} WITH (READCOMMITTED)
WHERE owner_id = @owner AND receipt_id = @id AND (available_at_ms IS NOT NULL OR completed_at_ms IS NOT NULL);";
        _reserve = $@"DECLARE @key nvarchar(255) = N'{names.Resource}:' + @owner + N':' + @id, @result int;
EXEC @result = sys.sp_getapplock @Resource = @key, @LockMode = 'Exclusive', @LockOwner = 'Transaction';
IF @result < 0 THROW 50000, 'Could not acquire the Route66 outbox receipt lock.', 1;
INSERT INTO {table} (owner_id, receipt_id)
SELECT @owner, @id WHERE NOT EXISTS (SELECT 1 FROM {table} WHERE owner_id = @owner AND receipt_id = @id);";
        _purge = $@"WITH expired AS (
    SELECT TOP (@count) * FROM {table} WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
    WHERE owner_id = @owner AND completed_at_ms <= {ReceiptDialect.Now} - @duration
    ORDER BY completed_at_ms, receipt_id
)
DELETE FROM expired;";
        const string reserved = "owner_id = @owner AND receipt_id = @id AND available_at_ms IS NULL AND completed_at_ms IS NULL";
        const string owned = "owner_id = @owner AND receipt_id = @id AND lease_id = @lease";
        _complete = $"UPDATE {table} SET completed_at_ms = {ReceiptDialect.Now} WHERE {reserved};";
        _commitBatch = $"UPDATE {table} SET payload = @payload, available_at_ms = {ReceiptDialect.Now} WHERE {reserved};";
        _claimNext = Claim(table, string.Empty);
        _claimById = Claim(table, " AND receipt_id = @id");
        _advance = $"UPDATE {table} SET next_index = @next WHERE {owned} AND next_index = @next - 1;";
        _finish = $@"UPDATE {table} SET next_index = @next, payload = NULL, lease_id = NULL,
available_at_ms = NULL, completed_at_ms = {ReceiptDialect.Now} WHERE {owned} AND next_index = @next - 1;";
        _defer = $"UPDATE {table} SET lease_id = NULL, available_at_ms = {ReceiptDialect.Now} + @duration WHERE {owned};";
    }

    /// <summary>Run the script in one transaction, including the schema lock.</summary>
    public static string GetCreateTableScript(SqlServerOutboxStoreOptions options) =>
        CreateTableScript((options ?? throw new ArgumentNullException(nameof(options))).GetNames());

    private static string CreateTableScript(ReceiptDialect names) =>
        $@"DECLARE @result int;
EXEC @result = sys.sp_getapplock @Resource = N'{names.Resource}', @LockMode = 'Exclusive', @LockOwner = 'Transaction';
IF @result < 0 THROW 50000, 'Could not acquire the Route66 outbox schema lock.', 1;
DECLARE @outbox nvarchar(max) = N'{names.Table.Replace("'", "''")}';
IF OBJECT_ID(@outbox, N'U') IS NULL
BEGIN
    CREATE TABLE {names.Table} (
        owner_id nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        receipt_id nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        payload nvarchar(max) NULL,
        next_index int NOT NULL DEFAULT 0,
        lease_id nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        available_at_ms bigint NULL,
        completed_at_ms bigint NULL,
        PRIMARY KEY (owner_id, receipt_id)
    );
END;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(@outbox, N'U')
    AND QUOTENAME(name) = N'{names.PendingIndex.Replace("'", "''")}')
    CREATE INDEX {names.PendingIndex} ON {names.Table}
        (owner_id, available_at_ms, receipt_id) WHERE available_at_ms IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(@outbox, N'U')
    AND QUOTENAME(name) = N'{names.CompletedIndex.Replace("'", "''")}')
    CREATE INDEX {names.CompletedIndex} ON {names.Table}
        (owner_id, completed_at_ms, receipt_id) WHERE completed_at_ms IS NOT NULL;";

    public Task InitializeAsync(CancellationToken token) => _database.InitializeAsync(_initialize, token);

    public Task<bool> IsCommittedAsync(string owner, string id, CancellationToken token) =>
        _database.ExistsAsync(_lookup, owner, id, token);

    public Task<IOutboxTransaction?> BeginAsync(string owner, string id, CancellationToken token) =>
        _database.ReserveAsync<IOutboxTransaction>(_reserve, owner, id,
            (connection, transaction) => new Session(this, owner, id, connection, transaction), token);

    private static string Claim(string table, string filter) =>
        $@"WITH candidate AS (
    SELECT TOP (1) * FROM {table} WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
    WHERE owner_id = @owner{filter} AND available_at_ms <= {ReceiptDialect.Now}
    ORDER BY available_at_ms, receipt_id
)
UPDATE candidate SET lease_id = @lease, available_at_ms = {ReceiptDialect.Now} + @duration
OUTPUT inserted.receipt_id, inserted.payload, inserted.next_index;";

    public async Task<OutboxBatch?> ClaimAsync(string owner, string? id, TimeSpan leaseDuration, CancellationToken token)
    {
        var lease = Guid.NewGuid().ToString("N");
        await using var connection = await _database.OpenAsync(token);
        await using var command = ReceiptDatabase.Command(connection, id is null ? _claimNext : _claimById, owner, id, lease);
        ReceiptDatabase.AddDuration(command, leaseDuration);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? new OutboxBatch(owner, reader.GetString(0), lease, reader.GetString(1), reader.GetInt32(2))
            : null;
    }

    public async Task<bool> AdvanceAsync(OutboxBatch batch, int nextIndex, bool completed, CancellationToken token)
    {
        await using var connection = await _database.OpenAsync(token);
        await using var command = ReceiptDatabase.Command(connection, completed ? _finish : _advance, batch.Owner, batch.Id, batch.LeaseId);
        ReceiptDatabase.Add(command, "@next", DbType.Int32, nextIndex);
        return await ReceiptDialect.AffectedAsync(command, token) == 1;
    }

    public async Task DeferAsync(OutboxBatch batch, TimeSpan delay, CancellationToken token)
    {
        await using var connection = await _database.OpenAsync(token);
        await using var command = ReceiptDatabase.Command(connection, _defer, batch.Owner, batch.Id, batch.LeaseId);
        ReceiptDatabase.AddDuration(command, delay);
        await command.ExecuteNonQueryAsync(token);
    }

    public Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token) =>
        _database.PurgeAsync(_purge, owner, retention, maxCount, token);

    private sealed class Session : ReceiptSession, IOutboxTransaction, IOutboxSession
    {
        private readonly SqlServerOutboxStore _store;

        public Session(SqlServerOutboxStore store, string owner, string id, DbConnection connection, DbTransaction transaction)
            : base(owner, id, connection, transaction) => _store = store;

        public Task CommitAsync(string? payload, CancellationToken token) =>
            CompleteAsync(payload is null ? _store._complete : _store._commitBatch, payload, token);
    }
}
