namespace Late4dTrain.Route66.Outbox;

// Each receipt holds one ordered batch. available_at_ms is its next attempt time, including the
// current lease if claimed. Both timestamps are Unix milliseconds from the database clock.
internal sealed class RelationalOutboxSql
{
    private readonly bool _postgres;
    private readonly string _table;
    private readonly string _now;

    public RelationalOutboxSql(bool postgres)
    {
        _postgres = postgres;
        _table = postgres ? "public.route66_outbox" : "dbo.route66_outbox";
        _now = postgres
            ? "CAST(EXTRACT(EPOCH FROM statement_timestamp()) * 1000 AS bigint)"
            : "DATEDIFF_BIG(millisecond, '19700101', SYSUTCDATETIME())";
    }

    // Serialize concurrent first starts. The schema lock is released with the initialization transaction.
    public string Initialize => _postgres
        ? $@"SELECT pg_advisory_xact_lock(hashtext('{_table}'));
CREATE TABLE IF NOT EXISTS {_table} (
    owner_id varchar(64) COLLATE ""C"" NOT NULL,
    receipt_id varchar(64) COLLATE ""C"" NOT NULL,
    payload text NULL,
    next_index integer NOT NULL DEFAULT 0,
    lease_id varchar(64) COLLATE ""C"" NULL,
    available_at_ms bigint NULL,
    completed_at_ms bigint NULL,
    PRIMARY KEY (owner_id, receipt_id)
);
CREATE INDEX IF NOT EXISTS route66_outbox_pending ON {_table}
    (owner_id, available_at_ms, receipt_id) WHERE available_at_ms IS NOT NULL;
CREATE INDEX IF NOT EXISTS route66_outbox_completed ON {_table}
    (owner_id, completed_at_ms, receipt_id) WHERE completed_at_ms IS NOT NULL;"
        : $@"DECLARE @result int;
EXEC @result = sys.sp_getapplock @Resource = N'{_table}', @LockMode = 'Exclusive', @LockOwner = 'Transaction';
IF @result < 0 THROW 50000, 'Could not acquire the Route66 outbox schema lock.', 1;
IF OBJECT_ID(N'{_table}', N'U') IS NULL
BEGIN
    CREATE TABLE {_table} (
        owner_id nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        receipt_id nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        payload nvarchar(max) NULL,
        next_index int NOT NULL DEFAULT 0,
        lease_id nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        available_at_ms bigint NULL,
        completed_at_ms bigint NULL,
        PRIMARY KEY (owner_id, receipt_id)
    );
    CREATE INDEX route66_outbox_pending ON {_table}
        (owner_id, available_at_ms, receipt_id) WHERE available_at_ms IS NOT NULL;
    CREATE INDEX route66_outbox_completed ON {_table}
        (owner_id, completed_at_ms, receipt_id) WHERE completed_at_ms IS NOT NULL;
END;";

    public string IsCommitted => $@"SELECT 1 FROM {_table}{(_postgres ? "" : " WITH (READCOMMITTED)")}
WHERE owner_id = @owner AND receipt_id = @id AND (available_at_ms IS NOT NULL OR completed_at_ms IS NOT NULL);";

    // On SQL Server lock just this receipt until commit. A serializable missing-key range
    // lock could block unrelated deliveries for the entire duration of a handler.
    public string Reserve => _postgres
        ? $@"INSERT INTO {_table} (owner_id, receipt_id) VALUES (@owner, @id)
ON CONFLICT (owner_id, receipt_id) DO NOTHING;"
        : $@"DECLARE @key nvarchar(255) = N'{_table}:' + @owner + N':' + @id, @result int;
EXEC @result = sys.sp_getapplock @Resource = @key, @LockMode = 'Exclusive', @LockOwner = 'Transaction';
IF @result < 0 THROW 50000, 'Could not acquire the Route66 outbox receipt lock.', 1;
INSERT INTO {_table} (owner_id, receipt_id)
SELECT @owner, @id WHERE NOT EXISTS (SELECT 1 FROM {_table} WHERE owner_id = @owner AND receipt_id = @id);";

    public string Commit(bool hasMessages)
    {
        var values = hasMessages ? $"payload = @payload, available_at_ms = {_now}" : $"completed_at_ms = {_now}";
        return $@"UPDATE {_table} SET {values}
WHERE owner_id = @owner AND receipt_id = @id AND available_at_ms IS NULL AND completed_at_ms IS NULL;";
    }

    public string Claim(bool byId)
    {
        var filter = byId ? " AND receipt_id = @id" : string.Empty;
        var due = $"owner_id = @owner{filter} AND available_at_ms <= {_now}";
        var lease = $"lease_id = @lease, available_at_ms = {_now} + @duration";
        return _postgres
            ? $@"WITH candidate AS (
    SELECT owner_id, receipt_id FROM {_table}
    WHERE {due} ORDER BY available_at_ms, receipt_id LIMIT 1 FOR UPDATE SKIP LOCKED
)
UPDATE {_table} AS batch SET {lease} FROM candidate
WHERE batch.owner_id = candidate.owner_id AND batch.receipt_id = candidate.receipt_id
RETURNING batch.receipt_id, batch.payload, batch.next_index;"
            : $@"WITH candidate AS (
    SELECT TOP (1) * FROM {_table} WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
    WHERE {due} ORDER BY available_at_ms, receipt_id
)
UPDATE candidate SET {lease}
OUTPUT inserted.receipt_id, inserted.payload, inserted.next_index;";
    }

    private const string Owned = "owner_id = @owner AND receipt_id = @id AND lease_id = @lease";

    public string Advance(bool completed)
    {
        var finish = completed ? $", payload = NULL, lease_id = NULL, available_at_ms = NULL, completed_at_ms = {_now}" : string.Empty;
        return $"UPDATE {_table} SET next_index = @next{finish} WHERE {Owned} AND next_index = @next - 1;";
    }

    public string Defer => $"UPDATE {_table} SET lease_id = NULL, available_at_ms = {_now} + @duration WHERE {Owned};";

    public string Purge => _postgres
        ? $@"WITH expired AS (
    SELECT owner_id, receipt_id FROM {_table}
    WHERE owner_id = @owner AND completed_at_ms <= {_now} - @duration
    ORDER BY completed_at_ms, receipt_id LIMIT @count FOR UPDATE SKIP LOCKED
)
DELETE FROM {_table} AS batch USING expired
WHERE batch.owner_id = expired.owner_id AND batch.receipt_id = expired.receipt_id;"
        : $@"WITH expired AS (
    SELECT TOP (@count) * FROM {_table} WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
    WHERE owner_id = @owner AND completed_at_ms <= {_now} - @duration
    ORDER BY completed_at_ms, receipt_id
)
DELETE FROM expired;";
}
