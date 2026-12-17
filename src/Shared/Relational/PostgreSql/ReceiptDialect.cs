using System.Data.Common;
using System.Text;
using Npgsql;

namespace Late4dTrain.Route66.Relational;

internal sealed class ReceiptDialect
{
    public const int PayloadSize = 0;
    public const string Now = "CAST(EXTRACT(EPOCH FROM statement_timestamp()) * 1000 AS bigint)";

    public string Table { get; }
    public string CompletedIndex { get; }
    public string PendingIndex { get; }
    public string Resource { get; }

    public ReceiptDialect(string schema, string table, string path = "Store")
    {
        Table = Quote(schema, $"{path}:Schema") + "." + Quote(table, $"{path}:TableName");
        CompletedIndex = Quote(table + "_completed", $"{path}:TableName");
        PendingIndex = Quote(table + "_pending", $"{path}:TableName");
        // PostgreSQL E literals treat backslashes specially. Keep the lock key identical
        // to previous deployments, independent of standard_conforming_strings.
        Resource = (schema + "." + table).Replace("\\", "\\\\").Replace("'", "''");
    }

    private static string Quote(string name, string setting)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) ||
            Encoding.UTF8.GetByteCount(name) > 63)
        {
            throw new ArgumentException($"Invalid PostgreSQL identifier or derived index name for {setting}.");
        }

        return "\"" + name.Replace("\"", "\"\"") + "\"";
    }

    public static Func<DbConnection> CreateFactory(string? connectionString, string path = "Store")
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException($"{path}:ConnectionString is required.");
        }

        try
        {
            _ = new NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or NotSupportedException)
        {
            // Driver parse errors can echo private configuration.
            throw new ArgumentException($"Invalid {path}:ConnectionString.");
        }

        return () => new NpgsqlConnection(connectionString);
    }

    public static Task<NpgsqlConnection> OpenAsync(Func<DbConnection> factory, CancellationToken token) =>
        ConnectionFactory.OpenAsync<NpgsqlConnection>(factory, token);

    public static Task<int> AffectedAsync(DbCommand command, CancellationToken token) =>
        command.ExecuteNonQueryAsync(token);
}
