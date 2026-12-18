using System.Data.Common;

namespace Late4dTrain.Route66.Recovery.Relational;

internal static class RecoveryDialect
{
    public const string Count = "COUNT";
    public const int PayloadSize = 0;
    public const string Top = "";
    public const string Limit = "LIMIT @count";
    public const string Endpoint = RecoveryPageSql.PostgreSqlEndpoint;
    public const string Unassigned = "endpoint_id=''";
    public static string Quarantined(string table) => RecoveryPageSql.PostgreSql(table);
    public static string Table(string name) => $"public.\"{name}\"";

    public static string Setup(string table, string name) => $@"
SELECT pg_advisory_xact_lock(hashtext('route66:recovery:{name}'));
CREATE TABLE IF NOT EXISTS {table} (
    owner_id varchar(64) COLLATE ""C"" NOT NULL,
    endpoint_id varchar(128) COLLATE ""C"" NOT NULL,
    entry_key varchar(64) COLLATE ""C"" NOT NULL,
    revision varchar(32) COLLATE ""C"" NOT NULL,
    status integer NOT NULL,
    available_at bigint NOT NULL,
    document text NOT NULL,
    PRIMARY KEY (owner_id, entry_key)
);
CREATE INDEX IF NOT EXISTS ""{name}_due"" ON {table} (owner_id, status, available_at, entry_key);
CREATE INDEX IF NOT EXISTS ""{name}_scope"" ON {table} (owner_id, endpoint_id, status, entry_key) INCLUDE (revision, available_at);
SELECT endpoint_id FROM {table} WHERE FALSE;";

    public static string Insert(string table) => $@"INSERT INTO {table}
(owner_id, endpoint_id, entry_key, revision, status, available_at, document)
VALUES (@owner, @endpoint, @key, @revision, @status, @available, @document)
ON CONFLICT (owner_id, entry_key) DO NOTHING";

    public static Task<int> AffectedAsync(DbCommand command, CancellationToken token) => command.ExecuteNonQueryAsync(token);
}
