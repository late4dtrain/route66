using System;
using System.Linq;
using System.Text;
using Npgsql;

namespace Late4dTrain.Route66.Sagas.PostgreSql;

public class PostgreSqlSagaStoreOptions
{
    public bool EnsureCreated { get; set; }
    public string ConnectionString { get; set; } = string.Empty;
    public string Schema { get; set; } = "public";
    public string TableName { get; set; } = "route66_sagas";

    internal PostgreSqlSagaStoreOptions Snapshot(bool hasFactory, string path = "Sagas:Store")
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
                _ = new NpgsqlConnectionStringBuilder(ConnectionString);
            }
            catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or NotSupportedException)
            {
                // Driver errors can contain credentials. Report only the configuration path.
                throw new ArgumentException($"Invalid {path}:ConnectionString.");
            }
        }

        return (PostgreSqlSagaStoreOptions)MemberwiseClone();
    }

    internal void ValidateNames(string path)
    {
        if (string.IsNullOrWhiteSpace(Schema) || Schema.Any(char.IsControl) || Encoding.UTF8.GetByteCount(Schema) > 63)
        {
            throw new InvalidOperationException($"{path}:Schema is not a valid PostgreSQL identifier.");
        }

        if (string.IsNullOrWhiteSpace(TableName) || TableName.Any(char.IsControl) || Encoding.UTF8.GetByteCount(TableName + "_unsent") > 63)
        {
            throw new InvalidOperationException($"{path}:TableName must be valid for both the table and its generated index.");
        }
    }

    // "schema"."table", with quotes escaped.
    internal string QualifiedTableName => $"{Quote(Schema)}.{Quote(TableName)}";

    internal string QualifiedSchemaName => Quote(Schema);

    private static string Quote(string identifier)
    {
        return $"\"{identifier.Replace("\"", "\"\"")}\"";
    }
}
