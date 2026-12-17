namespace Late4dTrain.Route66.Inbox;

internal sealed class RelationalInboxSql
{
    private const string Table = "public.route66_inbox";
    private const string Now = "CAST(EXTRACT(EPOCH FROM statement_timestamp()) * 1000 AS bigint)";

    // Serialize schema creation when several replicas start together.
    public string Initialize => $@"SELECT pg_advisory_xact_lock(hashtext('{Table}'));
CREATE TABLE IF NOT EXISTS {Table} (
    owner_id varchar(64) COLLATE ""C"" NOT NULL,
    receipt_id varchar(64) COLLATE ""C"" NOT NULL,
    completed_at_ms bigint NULL,
    PRIMARY KEY (owner_id, receipt_id)
);
CREATE INDEX IF NOT EXISTS route66_inbox_completed ON {Table}
    (owner_id, completed_at_ms, receipt_id) WHERE completed_at_ms IS NOT NULL;";

    public string IsCommitted => $@"SELECT 1 FROM {Table}
WHERE owner_id = @owner AND receipt_id = @id AND completed_at_ms IS NOT NULL;";

    public string Reserve => $@"INSERT INTO {Table} (owner_id, receipt_id) VALUES (@owner, @id)
ON CONFLICT (owner_id, receipt_id) DO NOTHING;";

    public string Complete => $@"UPDATE {Table} SET completed_at_ms = {Now}
WHERE owner_id = @owner AND receipt_id = @id AND completed_at_ms IS NULL;";

    public string Purge => $@"WITH expired AS (
    SELECT owner_id, receipt_id FROM {Table}
    WHERE owner_id = @owner AND completed_at_ms <= {Now} - @retention
    ORDER BY completed_at_ms, receipt_id LIMIT @count FOR UPDATE SKIP LOCKED
)
DELETE FROM {Table} AS receipt USING expired
WHERE receipt.owner_id = expired.owner_id AND receipt.receipt_id = expired.receipt_id;";
}
