namespace Late4dTrain.Route66.Recovery.Relational;

// Shared with execution-plan tests. The dialect supplies a validated table identifier and limit syntax.
internal static class RecoveryPageSql
{
    public const string Fields = "entry_key, revision, status, available_at, endpoint_id";
    // SQL Server pads the shorter operand for equality, even under a binary collation.
    public const string SqlServerEndpoint = "endpoint_id=@endpoint AND DATALENGTH(endpoint_id)=DATALENGTH(@endpoint)";
    public const string PostgreSqlEndpoint = "endpoint_id=@endpoint";

    public static string SqlServer(string table) => Quarantined(table, "TOP (@count)", "", SqlServerEndpoint,
        "DATALENGTH(entry_key)=128 AND entry_key NOT LIKE N'%[^0-9A-F]%'");

    public static string PostgreSql(string table) => Quarantined(table, "", "LIMIT @count", PostgreSqlEndpoint,
        "entry_key ~ '^[0-9A-F]{64}$'");

    private static string Quarantined(string table, string top, string limit, string endpoint, string validKey) =>
        $@"SELECT {top} {Fields} FROM {table}
WHERE owner_id=@owner AND {endpoint} AND status={(int)RecoveryStatus.Quarantined} AND entry_key>@after
AND {validKey}
ORDER BY entry_key {limit}";
}
