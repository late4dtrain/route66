namespace Late4dTrain.Route66.Outbox;

// Each receipt holds one ordered batch. available_at_ms is its next attempt time, including the
// current lease if claimed. Both timestamps are Unix milliseconds from the database clock.
internal sealed class RelationalOutboxSql
{
    private const string Table = "public.route66_outbox";
    private const string Now = "CAST(EXTRACT(EPOCH FROM statement_timestamp()) * 1000 AS bigint)";

    // Serialize concurrent first starts. The schema lock is released with the initialization transaction.
    public string Initialize => $@"SELECT pg_advisory_xact_lock(hashtext('{Table}'));
CREATE TABLE IF NOT EXISTS {Table} (
    owner_id varchar(64) COLLATE ""C"" NOT NULL,
    receipt_id varchar(64) COLLATE ""C"" NOT NULL,
    payload text NULL,
    next_index integer NOT NULL DEFAULT 0,
    lease_id varchar(64) COLLATE ""C"" NULL,
    available_at_ms bigint NULL,
    completed_at_ms bigint NULL,
    PRIMARY KEY (owner_id, receipt_id)
);
CREATE INDEX IF NOT EXISTS route66_outbox_pending ON {Table}
    (owner_id, available_at_ms, receipt_id) WHERE available_at_ms IS NOT NULL;
CREATE INDEX IF NOT EXISTS route66_outbox_completed ON {Table}
    (owner_id, completed_at_ms, receipt_id) WHERE completed_at_ms IS NOT NULL;";

    public string IsCommitted => $@"SELECT 1 FROM {Table}
WHERE owner_id = @owner AND receipt_id = @id AND (available_at_ms IS NOT NULL OR completed_at_ms IS NOT NULL);";

    public string Reserve => $@"INSERT INTO {Table} (owner_id, receipt_id) VALUES (@owner, @id)
ON CONFLICT (owner_id, receipt_id) DO NOTHING;";

    public string Commit(bool hasMessages)
    {
        var values = hasMessages ? $"payload = @payload, available_at_ms = {Now}" : $"completed_at_ms = {Now}";
        return $@"UPDATE {Table} SET {values}
WHERE owner_id = @owner AND receipt_id = @id AND available_at_ms IS NULL AND completed_at_ms IS NULL;";
    }

    public string Claim(bool byId)
    {
        var filter = byId ? " AND receipt_id = @id" : string.Empty;
        var due = $"owner_id = @owner{filter} AND available_at_ms <= {Now}";
        var lease = $"lease_id = @lease, available_at_ms = {Now} + @duration";
        return $@"WITH candidate AS (
    SELECT owner_id, receipt_id FROM {Table}
    WHERE {due} ORDER BY available_at_ms, receipt_id LIMIT 1 FOR UPDATE SKIP LOCKED
)
UPDATE {Table} AS batch SET {lease} FROM candidate
WHERE batch.owner_id = candidate.owner_id AND batch.receipt_id = candidate.receipt_id
RETURNING batch.receipt_id, batch.payload, batch.next_index;";
    }

    private const string Owned = "owner_id = @owner AND receipt_id = @id AND lease_id = @lease";

    public string Advance(bool completed)
    {
        var finish = completed ? $", payload = NULL, lease_id = NULL, available_at_ms = NULL, completed_at_ms = {Now}" : string.Empty;
        return $"UPDATE {Table} SET next_index = @next{finish} WHERE {Owned} AND next_index = @next - 1;";
    }

    public string Defer => $"UPDATE {Table} SET lease_id = NULL, available_at_ms = {Now} + @duration WHERE {Owned};";

    public string Purge => $@"WITH expired AS (
    SELECT owner_id, receipt_id FROM {Table}
    WHERE owner_id = @owner AND completed_at_ms <= {Now} - @duration
    ORDER BY completed_at_ms, receipt_id LIMIT @count FOR UPDATE SKIP LOCKED
)
DELETE FROM {Table} AS batch USING expired
WHERE batch.owner_id = expired.owner_id AND batch.receipt_id = expired.receipt_id;";
}
