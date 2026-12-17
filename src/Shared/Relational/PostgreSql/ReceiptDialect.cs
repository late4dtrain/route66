using Late4dTrain.Route66.Execution;
using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Text;
using Npgsql;

namespace Late4dTrain.Route66.Relational;

internal sealed class ReceiptDialect
{
    public const string Count = "COUNT";
    public const int PayloadSize = 0;
    // PostgreSQL rounds numeric-to-bigint casts. Never advance a deadline to the next millisecond early.
    public const string Now = "CAST(FLOOR(EXTRACT(EPOCH FROM statement_timestamp()) * 1000) AS bigint)";

    public string Table { get; }
    public string CompletedIndex { get; }
    public string PendingIndex { get; }
    public string QuarantineIndex { get; }
    public string Resource { get; }
    public object ReservationDomain { get; }
    public object? DatabaseLocation { get; }

    public ReceiptDialect(string schema, string table, string path = "Store", string? connectionString = null,
        string? reservationDomain = null)
    {
        Table = Quote(schema, $"{path}:Schema") + "." + Quote(table, $"{path}:TableName");
        CompletedIndex = Quote(table + "_completed", $"{path}:TableName");
        PendingIndex = Quote(table + "_pending", $"{path}:TableName");
        QuarantineIndex = Quote(table + "_parked", $"{path}:TableName");
        // Escape PostgreSQL E literals independently of standard_conforming_strings.
        Resource = (schema + "." + table).Replace("\\", "\\\\").Replace("'", "''");
        DatabaseLocation = Location(connectionString, path);
        ReservationDomain = DeliveryReservation.ForResource((typeof(NpgsqlConnection), Table),
            DatabaseLocation, reservationDomain);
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

        return () => new NpgsqlConnection(connectionString);
    }

    public static object? LocationOf(DbConnection connection) =>
        connection is NpgsqlConnection pg && Location(pg.ConnectionString, "transaction") is { } location &&
        location.Database == pg.Database ? location : null;

    public static bool Accepts(DbTransaction transaction) => transaction is NpgsqlTransaction;

    private static (string Host, int Port, string Database)? Location(string? connectionString, string path)
    {
        if (connectionString is null)
        {
            return null;
        }

        try
        {
            var settings = new NpgsqlConnectionStringBuilder(connectionString);
            if (string.IsNullOrWhiteSpace(settings.Host) || string.IsNullOrWhiteSpace(settings.Database))
            {
                return null;
            }

            var host = settings.Host!;
            var port = settings.Port;
            if (host.Contains(','))
            {
                // The driver can choose a different server on each open.
                return null;
            }

            if (host[0] != '@' && !host.Contains('/') && !host.Contains('\\'))
            {
                // Npgsql gives an inline port precedence. A bare IPv6 address has no port.
                var separator = host.LastIndexOf(':');
                if (separator > 0 && (host.IndexOf(':') == separator || host[separator - 1] == ']'))
                {
                    port = int.Parse(host.Substring(separator + 1), CultureInfo.InvariantCulture);
                    host = host.Substring(0, separator);
                }

                host = IPAddress.TryParse(host, out var address) ? address.ToString() : host.ToUpperInvariant();
            }

            return (host, port, settings.Database);
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or NotSupportedException)
        {
            // Driver parse errors can echo private configuration.
            throw new ArgumentException($"Invalid {path}:ConnectionString.");
        }
    }

    public static Task<NpgsqlConnection> OpenAsync(Func<DbConnection> factory, CancellationToken token) =>
        ConnectionFactory.OpenAsync<NpgsqlConnection>(factory, token);

    public static Task<int> AffectedAsync(DbCommand command, CancellationToken token) =>
        command.ExecuteNonQueryAsync(token);
}
