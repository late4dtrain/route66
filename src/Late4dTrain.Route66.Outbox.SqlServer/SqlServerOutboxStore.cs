using Late4dTrain.Route66.Execution;
using System.Data;
using System.Data.Common;
using Late4dTrain.Route66.Relational;

namespace Late4dTrain.Route66.Outbox.SqlServer;

/// <summary>SQL Server outbox receipts and enlisted writes on one connection per attempt.</summary>
public sealed class SqlServerOutboxStore : IBorrowedOutboxStore, IOutboxReceiptLookup, IReservationDomain
{
    public object ReservationDomain { get; }

    private readonly ReceiptDatabase _database;
    private readonly OutboxTransactions _transactions;
    private const string Now = ReceiptDialect.Now;
    private readonly string _initialize;
    private readonly string _lookup;
    private readonly string _purge;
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
WHERE owner_id = @owner AND receipt_id = @id
    AND (available_at_ms IS NOT NULL OR completed_at_ms IS NOT NULL OR pending_children > 0);";
        var reserve = $@"DECLARE @key nvarchar(255) = N'{names.Resource}:' + @owner + N':' + @id, @result int;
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
        const string owned = "owner_id = @owner AND receipt_id = @id AND lease_id = @lease AND available_at_ms > " + Now;
        const string finishChild = owned + " AND parent_id IS NOT NULL AND next_index = 0";
        const string cancellable = "owner_id = @owner AND receipt_id = @id AND parent_id IS NOT NULL AND lease_id IS NULL AND due_at_ms > " + Now;
        _transactions = new OutboxTransactions(_database, names, reserve,
            $"SELECT operation_data FROM {table} WITH (READCOMMITTED) WHERE owner_id = @owner AND receipt_id = @id;",
            $"DELETE FROM {table} OUTPUT deleted.parent_id WHERE {finishChild};",
            $"SELECT 1 FROM {table} WITH (UPDLOCK) WHERE {cancellable};",
            $"DELETE FROM {table} OUTPUT deleted.parent_id WHERE {cancellable};");
        _claimNext = Claim(table, string.Empty);
        _claimById = Claim(table, " AND receipt_id = @id");
        _advance = $"UPDATE {table} SET next_index = @next WHERE {owned} AND parent_id IS NULL AND next_index = @next - 1;";
        _finish = $@"UPDATE {table} SET next_index = @next, payload = NULL, lease_id = NULL,
available_at_ms = NULL, completed_at_ms = CASE WHEN pending_children = 0 THEN {Now} END
WHERE {owned} AND parent_id IS NULL AND next_index = @next - 1;";
        _defer = $"UPDATE {table} SET lease_id = NULL, available_at_ms = {Now} + @duration WHERE {owned};";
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
        operation_data nvarchar(max) NULL,
        parent_id nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        pending_children int NOT NULL DEFAULT 0,
        payload nvarchar(max) NULL,
        next_index int NOT NULL DEFAULT 0,
        lease_id nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        due_at_ms bigint NULL,
        available_at_ms bigint NULL,
        completed_at_ms bigint NULL,
        PRIMARY KEY (owner_id, receipt_id)
    );
END;
-- Require every outbox column before provisioning indexes on an existing table.
SELECT owner_id, receipt_id, operation_data, parent_id, pending_children, payload,
       next_index, lease_id, due_at_ms, available_at_ms, completed_at_ms
FROM {names.Table} WHERE 1 = 0;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(@outbox, N'U')
    AND QUOTENAME(name) = N'{names.PendingIndex.Replace("'", "''")}')
    CREATE INDEX {names.PendingIndex} ON {names.Table}
        (owner_id, available_at_ms, receipt_id) WHERE available_at_ms IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(@outbox, N'U')
    AND QUOTENAME(name) = N'{names.CompletedIndex.Replace("'", "''")}')
    CREATE INDEX {names.CompletedIndex} ON {names.Table}
        (owner_id, completed_at_ms, receipt_id) WHERE completed_at_ms IS NOT NULL;";

    public Task InitializeAsync(CancellationToken token) => _transactions.InitializeAsync(_initialize, token);

    public Task<bool> IsCommittedAsync(string owner, string id, CancellationToken token) =>
        _database.ExistsAsync(_lookup, owner, id, token);

    public Task<IOutboxTransaction?> BeginAsync(string owner, string id, CancellationToken token) =>
        _transactions.BeginAsync(owner, id, token);

    public Task<IOutboxTransaction?> BeginBorrowedAsync(string owner, string id, object transaction, CancellationToken token) =>
        _transactions.BeginBorrowedAsync(owner, id, transaction, token);

    public Task<string?> FindOperationAsync(string owner, string id, CancellationToken token) =>
        _transactions.FindOperationAsync(owner, id, token);

    public Task<bool> CancelAsync(string owner, string id, CancellationToken token) =>
        _transactions.FinishChildAsync(owner, id, null, token);

    private static string Claim(string table, string filter) =>
        $@"WITH candidate AS (
    SELECT TOP (1) * FROM {table} WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
    WHERE owner_id = @owner{filter} AND available_at_ms <= {Now}
    ORDER BY available_at_ms, receipt_id
)
UPDATE candidate SET lease_id = @lease, available_at_ms = {Now} + @duration
OUTPUT inserted.receipt_id, inserted.payload, inserted.next_index, inserted.due_at_ms;";

    public async Task<OutboxBatch?> ClaimAsync(string owner, string? id, TimeSpan leaseDuration, CancellationToken token)
    {
        var lease = Guid.NewGuid().ToString("N");
        await using var connection = await _database.OpenAsync(token);
        await using var command = ReceiptDatabase.Command(connection, id is null ? _claimNext : _claimById, owner, id, lease);
        ReceiptDatabase.AddDuration(command, leaseDuration);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? new OutboxBatch(owner, reader.GetString(0), lease, reader.GetString(1), reader.GetInt32(2),
                reader.IsDBNull(3) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)))
            : null;
    }

    public async Task<bool> AdvanceAsync(OutboxBatch batch, int nextIndex, bool completed, CancellationToken token)
    {
        if (batch.DueAt is not null)
        {
            return completed && nextIndex == 1 &&
                await _transactions.FinishChildAsync(batch.Owner, batch.Id, batch.LeaseId, token);
        }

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
}
