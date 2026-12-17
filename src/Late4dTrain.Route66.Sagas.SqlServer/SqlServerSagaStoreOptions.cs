using System;
using System.Linq;
using Microsoft.Data.SqlClient;

namespace Late4dTrain.Route66.Sagas.SqlServer;

public class SqlServerSagaStoreOptions
{
    public bool EnsureCreated { get; set; }
    /// <summary>Use the version 2 binary primary key. Existing tables require a separate offline migration.</summary>
    public bool UseExactKeys { get; set; }
    public string ConnectionString { get; set; } = string.Empty;
    public string Schema { get; set; } = "dbo";
    public string TableName { get; set; } = "Route66Sagas";

    internal SqlServerSagaStoreOptions Snapshot(bool hasFactory, string path = "Sagas:Store")
    {
        if (hasFactory && !string.IsNullOrEmpty(ConnectionString))
        {
            throw new InvalidOperationException($"{path}:ConnectionString cannot be combined with a connection factory.");
        }

        if (!hasFactory && string.IsNullOrWhiteSpace(ConnectionString))
        {
            throw new InvalidOperationException($"{path}:ConnectionString is required.");
        }

        ValidateNames(path);
        if (!hasFactory)
        {
            try
            {
                _ = new SqlConnectionStringBuilder(ConnectionString);
            }
            catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or NotSupportedException)
            {
                // Driver errors can contain credentials. Report only the configuration path.
                throw new ArgumentException($"Invalid {path}:ConnectionString.");
            }
        }

        return (SqlServerSagaStoreOptions)MemberwiseClone();
    }

    internal void ValidateNames(string path)
    {
        if (string.IsNullOrWhiteSpace(Schema) || Schema.Any(char.IsControl) || Schema.Length > 128 || Schema.EndsWith(" ", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{path}:Schema is not a valid SQL Server identifier.");
        }

        if (string.IsNullOrWhiteSpace(TableName) || TableName.Any(char.IsControl)
            || "IX__Unsent".Length + TableName.Length > 128 || TableName.EndsWith(" ", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{path}:TableName must be valid for both the table and its generated index.");
        }
    }

    // [schema].[table], with brackets escaped.
    internal string QualifiedTableName => $"{Quote(Schema)}.{Quote(TableName)}";

    internal string QualifiedSchemaName => Quote(Schema);

    private static string Quote(string identifier)
    {
        return $"[{identifier.Replace("]", "]]")}]";
    }
}
