using Late4dTrain.Route66.Execution;
using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace Late4dTrain.Route66.Relational;

internal sealed class ReceiptDialect
{
    public const string Count = "COUNT_BIG";
    // SqlClient requires nvarchar(max) for batches longer than 4,000 characters.
    public const int PayloadSize = -1;
    public const string Now = "DATEDIFF_BIG(millisecond, '19700101', SYSUTCDATETIME())";

    public string Table { get; }
    public string CompletedIndex { get; }
    public string PendingIndex { get; }
    public string QuarantineIndex { get; }
    public string Resource { get; }

    // Both features take the same application lock for a given resource. Also guard
    // against a row lock on databases with case-insensitive identifiers.
    public object ReservationDomain { get; }
    public object? DatabaseLocation { get; }

    public ReceiptDialect(string schema, string table, string path = "Store", string? connectionString = null,
        string? reservationDomain = null)
    {
        Table = Quote(schema, $"{path}:Schema") + "." + Quote(table, $"{path}:TableName");
        CompletedIndex = Quote(table + "_completed", $"{path}:TableName");
        PendingIndex = Quote(table + "_pending", $"{path}:TableName");
        QuarantineIndex = Quote(table + "_parked", $"{path}:TableName");
        // Leave room for the two 64-character keys and two separators within the 255-character lock.
        var resource = schema + "." + table;
        if (resource.Length > 125)
        {
            throw new ArgumentException($"{path}:Schema and {path}:TableName exceed the SQL Server receipt lock length.");
        }

        Resource = resource.Replace("'", "''");
        var location = Location(connectionString, path);
        DatabaseLocation = location;
        ReservationDomain = DeliveryReservation.ForResource((typeof(SqlConnection), Resource.ToUpperInvariant()),
            location is { } key ? (key.Server, key.Database.ToUpperInvariant()) : null, reservationDomain);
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

        return () => new SqlConnection(connectionString);
    }

    // Keep the actual database case for staging, even though nested lock detection is conservative.
    public static object? LocationOf(DbConnection connection) =>
        connection is SqlConnection sql && Location(sql.ConnectionString, "transaction") is { } location &&
        location.Database == sql.Database ? location : null;

    public static bool Accepts(DbTransaction transaction) => transaction is SqlTransaction;

    private static (string Server, string Database)? Location(string? connectionString, string path)
    {
        if (connectionString is null)
        {
            return null;
        }

        try
        {
            var settings = new SqlConnectionStringBuilder(connectionString);
            if (string.IsNullOrWhiteSpace(settings.DataSource) || string.IsNullOrWhiteSpace(settings.InitialCatalog))
            {
                return null;
            }

            var server = settings.DataSource.Trim().ToUpperInvariant();
            if (server.StartsWith("TCP:", StringComparison.Ordinal))
            {
                server = server.Substring(4);
            }

            if (server.EndsWith(",1433", StringComparison.Ordinal))
            {
                server = server.Substring(0, server.Length - 5);
            }

            return (server, settings.InitialCatalog);
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or NotSupportedException)
        {
            // Driver parse errors can echo private configuration.
            throw new ArgumentException($"Invalid {path}:ConnectionString.");
        }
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
