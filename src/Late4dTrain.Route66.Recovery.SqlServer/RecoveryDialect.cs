using System.Data.Common;

namespace Late4dTrain.Route66.Recovery.Relational;

internal static class RecoveryDialect
{
    public const string Count = "COUNT_BIG";
    public const int PayloadSize = -1;
    public const string Top = "TOP (@count)";
    public const string Limit = "";
    public const string Endpoint = RecoveryPageSql.SqlServerEndpoint;
    public const string Unassigned = "DATALENGTH(endpoint_id)=0";
    public static string Quarantined(string table) => RecoveryPageSql.SqlServer(table);
    public static string Table(string name) => $"[dbo].[{name}]";

    public static string Setup(string table, string name) => $@"
DECLARE @result int;
EXEC @result = sys.sp_getapplock @Resource = N'route66:recovery:{name}', @LockMode = 'Exclusive', @LockOwner = 'Transaction';
IF @result < 0 THROW 51067, 'Could not lock the recovery schema.', 1;
IF OBJECT_ID(N'{table}', N'U') IS NULL
CREATE TABLE {table} (
    owner_id nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    endpoint_id nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    entry_key nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    revision nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
    status int NOT NULL,
    available_at bigint NOT NULL,
    document nvarchar(max) NOT NULL,
    PRIMARY KEY (owner_id, entry_key)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{table}') AND name = N'{name}_due')
CREATE INDEX [{name}_due] ON {table} (owner_id, status, available_at, entry_key);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{table}') AND name = N'{name}_scope')
CREATE INDEX [{name}_scope] ON {table} (owner_id, endpoint_id, status, entry_key) INCLUDE (revision, available_at);
SELECT TOP (0) endpoint_id FROM {table};";

    public static string Insert(string table) => $@"INSERT INTO {table}
(owner_id, endpoint_id, entry_key, revision, status, available_at, document)
SELECT @owner, @endpoint, @key, @revision, @status, @available, @document
WHERE NOT EXISTS (SELECT 1 FROM {table} WITH (UPDLOCK, HOLDLOCK) WHERE owner_id=@owner AND entry_key=@key)";

    public static async Task<int> AffectedAsync(DbCommand command, CancellationToken token)
    {
        command.CommandText += "; SELECT @@ROWCOUNT;";
        return (int)(await command.ExecuteScalarAsync(token))!;
    }
}
