using System;

namespace Late4dTrain.Route66.Sagas.PostgreSql;

public class PostgreSqlSagaStoreOptions
{
    public string ConnectionString { get; set; } = string.Empty;
    public string Schema { get; set; } = "public";
    public string TableName { get; set; } = "route66_sagas";

    // "schema"."table", with quotes escaped.
    internal string QualifiedTableName => $"{Quote(Schema)}.{Quote(TableName)}";

    internal string QualifiedSchemaName => Quote(Schema);

    private static string Quote(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new ArgumentException("A PostgreSQL schema or table name can't be empty.");
        }

        return $"\"{identifier.Replace("\"", "\"\"")}\"";
    }
}
