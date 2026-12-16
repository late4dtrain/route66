namespace Late4dTrain.Route66.Inbox;

internal sealed class RelationalInboxSql
{
    private readonly bool _postgres;
    private readonly string _table;
    private readonly string _now;

    public RelationalInboxSql(bool postgres)
    {
        _postgres = postgres;
        _table = postgres ? "public.route66_inbox" : "dbo.route66_inbox";
        // Retention starts when the handler finishes, even after a long transaction.
        _now = postgres
            ? "CAST(EXTRACT(EPOCH FROM statement_timestamp()) * 1000 AS bigint)"
            : "DATEDIFF_BIG(millisecond, '19700101', SYSUTCDATETIME())";
    }

    // Serialize schema creation when several replicas start together.
    public string Initialize => _postgres
        ? $@"SELECT pg_advisory_xact_lock(hashtext('{_table}'));
CREATE TABLE IF NOT EXISTS {_table} (
    owner_id varchar(64) COLLATE ""C"" NOT NULL,
    receipt_id varchar(64) COLLATE ""C"" NOT NULL,
    completed_at_ms bigint NULL,
    PRIMARY KEY (owner_id, receipt_id)
);
CREATE INDEX IF NOT EXISTS route66_inbox_completed ON {_table}
    (owner_id, completed_at_ms, receipt_id) WHERE completed_at_ms IS NOT NULL;"
        : $@"DECLARE @result int;
EXEC @result = sys.sp_getapplock @Resource = N'{_table}', @LockMode = 'Exclusive', @LockOwner = 'Transaction';
IF @result < 0 THROW 50000, 'Could not acquire the Route66 inbox schema lock.', 1;
IF OBJECT_ID(N'{_table}', N'U') IS NULL
    CREATE TABLE {_table} (
        owner_id nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        receipt_id nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        completed_at_ms bigint NULL,
        PRIMARY KEY (owner_id, receipt_id)
    );
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{_table}') AND name = N'route66_inbox_completed')
    CREATE INDEX route66_inbox_completed ON {_table}
        (owner_id, completed_at_ms, receipt_id) WHERE completed_at_ms IS NOT NULL;";

    public string IsCommitted => $@"SELECT 1 FROM {_table}{(_postgres ? "" : " WITH (READCOMMITTED)")}
WHERE owner_id = @owner AND receipt_id = @id AND completed_at_ms IS NOT NULL;";

    // A competing delivery waits for the first transaction's outcome. On SQL Server use
    // a transaction-owned lock per receipt to avoid blocking inserts of unrelated keys.
    public string Reserve => _postgres
        ? $@"INSERT INTO {_table} (owner_id, receipt_id) VALUES (@owner, @id)
ON CONFLICT (owner_id, receipt_id) DO NOTHING;"
        : $@"DECLARE @key nvarchar(255) = N'{_table}:' + @owner + N':' + @id, @result int;
EXEC @result = sys.sp_getapplock @Resource = @key, @LockMode = 'Exclusive', @LockOwner = 'Transaction';
IF @result < 0 THROW 50000, 'Could not acquire the Route66 inbox receipt lock.', 1;
INSERT INTO {_table} (owner_id, receipt_id)
SELECT @owner, @id WHERE NOT EXISTS (SELECT 1 FROM {_table} WHERE owner_id = @owner AND receipt_id = @id);";

    public string Complete => $@"UPDATE {_table} SET completed_at_ms = {_now}
WHERE owner_id = @owner AND receipt_id = @id AND completed_at_ms IS NULL;";

    public string Purge => _postgres
        ? $@"WITH expired AS (
    SELECT owner_id, receipt_id FROM {_table}
    WHERE owner_id = @owner AND completed_at_ms <= {_now} - @retention
    ORDER BY completed_at_ms, receipt_id LIMIT @count FOR UPDATE SKIP LOCKED
)
DELETE FROM {_table} AS receipt USING expired
WHERE receipt.owner_id = expired.owner_id AND receipt.receipt_id = expired.receipt_id;"
        : $@"WITH expired AS (
    SELECT TOP (@count) * FROM {_table} WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
    WHERE owner_id = @owner AND completed_at_ms <= {_now} - @retention
    ORDER BY completed_at_ms, receipt_id
)
DELETE FROM expired;";
}
