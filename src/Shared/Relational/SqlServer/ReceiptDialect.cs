using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace Late4dTrain.Route66.Relational;

internal sealed class ReceiptDialect
{
    // SqlClient requires nvarchar(max) for batches longer than 4,000 characters.
    public const int PayloadSize = -1;
    public const string Now = "DATEDIFF_BIG(millisecond, '19700101', SYSUTCDATETIME())";

    public string Table { get; }
    public string CompletedIndex { get; }
    public string PendingIndex { get; }
    public string Resource { get; }

    public ReceiptDialect(string schema, string table, string path = "Store")
    {
        Table = Quote(schema, $"{path}:Schema") + "." + Quote(table, $"{path}:TableName");
        CompletedIndex = Quote(table + "_completed", $"{path}:TableName");
        PendingIndex = Quote(table + "_pending", $"{path}:TableName");
        // The default resource names are shared with previous deployments. Leave room for
        // the two 64-character keys and two separators within the 255-character lock.
        var resource = schema + "." + table;
        if (resource.Length > 125)
        {
            throw new ArgumentException($"{path}:Schema and {path}:TableName exceed the SQL Server receipt lock length.");
        }

        Resource = resource.Replace("'", "''");
    }

    private static string Quote(string name, string setting)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) ||
            name.Length > 128 || name.EndsWith(" ", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Invalid SQL Server identifier or derived index name for {setting}.");
        }

        return "[" + name.Replace("]", "]]") + "]";
    }

    public static Func<DbConnection> CreateFactory(string? connectionString, string path = "Store")
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException($"{path}:ConnectionString is required.");
        }

        try
        {
            _ = new SqlConnectionStringBuilder(connectionString);
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or NotSupportedException)
        {
            // Driver parse errors can echo private configuration.
            throw new ArgumentException($"Invalid {path}:ConnectionString.");
        }

        return () => new SqlConnection(connectionString);
    }

    public static Task<SqlConnection> OpenAsync(Func<DbConnection> factory, CancellationToken token) =>
        ConnectionFactory.OpenAsync<SqlConnection>(factory, token);

    public static async Task<int> AffectedAsync(DbCommand command, CancellationToken token)
    {
        // SET NOCOUNT ON can suppress the ExecuteNonQuery count.
        command.CommandText += "\nSELECT @@ROWCOUNT;";
        return (int)(await command.ExecuteScalarAsync(token))!;
    }
}
