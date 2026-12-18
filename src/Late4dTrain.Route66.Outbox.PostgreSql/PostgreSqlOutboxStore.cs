using Late4dTrain.Route66.Execution;
using System.Data;
using System.Data.Common;
using Late4dTrain.Route66.Relational;

namespace Late4dTrain.Route66.Outbox.PostgreSql;

/// <summary>PostgreSQL outbox receipts and enlisted writes on one connection per attempt.</summary>
public sealed class PostgreSqlOutboxStore : IBorrowedOutboxStore, IOutboxRecoveryStore, IOutboxLeaseStore, IOutboxReceiptLookup, IOutboxWorkQuery, IReservationDomain
{
    public object ReservationDomain { get; }

    private readonly ReceiptDatabase _database;
    private readonly OutboxTransactions _transactions;
    private readonly OutboxRecoveryQueries _recovery;
    private const string Now = ReceiptDialect.Now;
    private readonly string _initialize;
    private readonly string _lookup;
    private readonly string _purge;
    private readonly string _claimNext;
    private readonly string _claimById;
    private readonly string _advance;
    private readonly string _finish;
    private readonly string _defer;

    public PostgreSqlOutboxStore(PostgreSqlOutboxStoreOptions options)
        : this(ReceiptDialect.CreateFactory((options ?? throw new ArgumentNullException(nameof(options))).ConnectionString),
            options.GetNames())
    { }

    public PostgreSqlOutboxStore(Func<DbConnection> factory, PostgreSqlOutboxStoreOptions? options = null)
        : this(factory, (options ?? new PostgreSqlOutboxStoreOptions()).GetNames())
    {
        if (options?.ConnectionString is not null)
        {
            throw new InvalidOperationException("A connection factory conflicts with Store:ConnectionString.");
        }
    }

    internal PostgreSqlOutboxStore(Func<DbConnection> factory, ReceiptDialect names)
    {
        _database = new ReceiptDatabase(factory);
        var table = names.Table;
        ReservationDomain = names.ReservationDomain;
        _initialize = CreateTableScript(names);
        _lookup = $@"SELECT 1 FROM {table}
WHERE owner_id = @owner AND receipt_id = @id
    AND (available_at_ms IS NOT NULL OR completed_at_ms IS NOT NULL OR pending_children > 0 OR quarantine_revision IS NOT NULL);";
        _recovery = new OutboxRecoveryQueries(_database, table, $@"SELECT receipt_id, quarantine_revision, recovery_data FROM {table}
WHERE owner_id = @owner AND receipt_id > @id AND quarantine_revision IS NOT NULL
ORDER BY receipt_id LIMIT @count;");
        var reserve = $@"INSERT INTO {table} (owner_id, receipt_id) VALUES (@owner, @id)
ON CONFLICT (owner_id, receipt_id) DO NOTHING;";
        _purge = $@"WITH expired AS (
    SELECT owner_id, receipt_id FROM {table}
    WHERE owner_id = @owner AND completed_at_ms <= {ReceiptDialect.Now} - @duration
    ORDER BY completed_at_ms, receipt_id LIMIT @count FOR UPDATE SKIP LOCKED
)
DELETE FROM {table} AS receipt USING expired
WHERE receipt.owner_id = expired.owner_id AND receipt.receipt_id = expired.receipt_id;";
        const string owned = "owner_id = @owner AND receipt_id = @id AND lease_id = @lease AND available_at_ms > " + Now;
        const string finishChild = owned + " AND parent_id IS NOT NULL AND next_index = 0";
        const string cancellable = "owner_id = @owner AND receipt_id = @id AND parent_id IS NOT NULL AND lease_id IS NULL AND recovery_data IS NULL AND due_at_ms > " + Now;
        _transactions = new OutboxTransactions(_database, names, reserve,
            $"SELECT operation_data FROM {table} WHERE owner_id = @owner AND receipt_id = @id;",
            $"DELETE FROM {table} WHERE {finishChild} RETURNING parent_id;",
            $@"UPDATE {table} SET next_index = 1, lease_id = NULL, payload = NULL, attempt_data = NULL,
available_at_ms = NULL, completed_at_ms = {Now} WHERE {finishChild} RETURNING parent_id;",
            $"SELECT 1 FROM {table} WHERE {cancellable} FOR UPDATE;",
            $"DELETE FROM {table} WHERE {cancellable} RETURNING parent_id;");
        _claimNext = Claim(table, string.Empty);
        _claimById = Claim(table, " AND receipt_id = @id");
        _advance = $"UPDATE {table} SET next_index = @next, attempt_data = NULL WHERE {owned} AND parent_id IS NULL AND next_index = @next - 1;";
        _finish = $@"UPDATE {table} SET next_index = @next, payload = NULL, lease_id = NULL, attempt_data = NULL,
available_at_ms = NULL, completed_at_ms = CASE WHEN pending_children = 0 THEN {Now} END
WHERE {owned} AND parent_id IS NULL AND next_index = @next - 1;";
        _defer = $"UPDATE {table} SET lease_id = NULL, available_at_ms = {Now} + @duration WHERE {owned};";
    }

    /// <summary>Run the script in one transaction, including the schema lock.</summary>
    public static string GetCreateTableScript(PostgreSqlOutboxStoreOptions options) =>
        CreateTableScript((options ?? throw new ArgumentNullException(nameof(options))).GetNames());

    private static string CreateTableScript(ReceiptDialect names) =>
        $@"SELECT pg_advisory_xact_lock(hashtext(E'{names.Resource}'));
CREATE TABLE IF NOT EXISTS {names.Table} (
    owner_id varchar(64) COLLATE ""C"" NOT NULL,
    receipt_id varchar(64) COLLATE ""C"" NOT NULL,
    operation_data text NULL,
    recovery_data text NULL,
    attempt_data text NULL,
    quarantine_revision varchar(32) COLLATE ""C"" NULL,
    parent_id varchar(64) COLLATE ""C"" NULL,
    pending_children integer NOT NULL DEFAULT 0,
    payload text NULL,
    next_index integer NOT NULL DEFAULT 0,
    lease_id varchar(64) COLLATE ""C"" NULL,
    due_at_ms bigint NULL,
    available_at_ms bigint NULL,
    completed_at_ms bigint NULL,
    PRIMARY KEY (owner_id, receipt_id)
);
-- Require every outbox column before provisioning indexes on an existing table.
SELECT owner_id, receipt_id, operation_data, recovery_data, attempt_data, quarantine_revision, parent_id, pending_children, payload,
       next_index, lease_id, due_at_ms, available_at_ms, completed_at_ms
FROM {names.Table} WHERE FALSE;
CREATE INDEX IF NOT EXISTS {names.PendingIndex} ON {names.Table}
    (owner_id, available_at_ms, receipt_id) WHERE available_at_ms IS NOT NULL;
CREATE INDEX IF NOT EXISTS {names.CompletedIndex} ON {names.Table}
    (owner_id, completed_at_ms, receipt_id) WHERE completed_at_ms IS NOT NULL;
CREATE INDEX IF NOT EXISTS {names.QuarantineIndex} ON {names.Table}
    (owner_id, receipt_id) WHERE quarantine_revision IS NOT NULL;";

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
    SELECT owner_id, receipt_id FROM {table}
    WHERE owner_id = @owner{filter} AND available_at_ms <= {Now}
    ORDER BY available_at_ms, receipt_id LIMIT 1 FOR UPDATE SKIP LOCKED
)
UPDATE {table} AS batch SET lease_id = @lease, available_at_ms = {Now} + @duration
FROM candidate
WHERE batch.owner_id = candidate.owner_id AND batch.receipt_id = candidate.receipt_id
RETURNING batch.receipt_id, batch.payload, batch.next_index, batch.due_at_ms, batch.recovery_data, batch.attempt_data;";

    public async Task<OutboxBatch?> ClaimAsync(string owner, string? id, TimeSpan leaseDuration, CancellationToken token)
    {
        var lease = Guid.NewGuid().ToString("N");
        await using var connection = await _database.OpenAsync(token);
        await using var command = ReceiptDatabase.Command(connection, id is null ? _claimNext : _claimById, owner, id, lease);
        ReceiptDatabase.AddDuration(command, leaseDuration);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? new OutboxBatch(owner, reader.GetString(0), lease, reader.GetString(1), reader.GetInt32(2),
                reader.IsDBNull(3) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5))
            : null;
    }

    public async Task<bool> AdvanceAsync(OutboxBatch batch, int nextIndex, bool completed, CancellationToken token)
    {
        if (batch.DueAt is not null)
        {
            return completed && nextIndex == 1 &&
                await _transactions.FinishChildAsync(batch.Owner, batch.Id, batch.LeaseId, token, batch.RecoveryData is not null);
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

    public Task<bool> TryRenewAsync(OutboxBatch batch, int cursor, TimeSpan leaseDuration, string? attemptData, CancellationToken token) =>
        _recovery.TryRenewAsync(batch, cursor, leaseDuration, attemptData, token);

    public Task<bool> TryFailAsync(OutboxBatch batch, int cursor, string recoveryData, Guid? quarantineRevision,
        TimeSpan retryDelay, CancellationToken token) =>
        _recovery.TryFailAsync(batch, cursor, recoveryData, quarantineRevision, retryDelay, token);

    public Task<IReadOnlyList<OutboxRecoveryRow>> ListQuarantinedAsync(string owner, string? afterId, int count, CancellationToken token) =>
        _recovery.ListQuarantinedAsync(owner, afterId, count, token);

    public Task<OutboxRecoveryRow?> FindRecoveryAsync(string owner, string id, CancellationToken token) =>
        _recovery.FindRecoveryAsync(owner, id, token);

    public Task<bool> TryResumeAsync(string owner, string id, Guid revision, string recoveryData, CancellationToken token) =>
        _recovery.TryResumeAsync(owner, id, revision, recoveryData, token);

    public Task<Diagnostics.WorkSample> ReadWorkAsync(string owner, TimeSpan retention, CancellationToken token) =>
        _recovery.ReadWorkAsync(owner, retention, token);

    public Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token) =>
        _database.PurgeAsync(_purge, owner, retention, maxCount, token);
}
