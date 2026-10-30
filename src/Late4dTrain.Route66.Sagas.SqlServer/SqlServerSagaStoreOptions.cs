using System;

namespace Late4dTrain.Route66.Sagas.SqlServer;

public class SqlServerSagaStoreOptions
{
    public string ConnectionString { get; set; } = string.Empty;
    public string Schema { get; set; } = "dbo";
    public string TableName { get; set; } = "Route66Sagas";

    // [schema].[table], with brackets escaped.
    internal string QualifiedTableName => $"{Quote(Schema)}.{Quote(TableName)}";

    internal string QualifiedSchemaName => Quote(Schema);

    private static string Quote(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new ArgumentException("A SQL Server schema or table name can't be empty.");
        }

        return $"[{identifier.Replace("]", "]]")}]";
    }
}
