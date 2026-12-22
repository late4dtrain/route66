using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Late4dTrain.Route66.Testing;

// Compiled only into the SQL test projects and the trusted Azure SQL probe.
// Keep the xUnit theory's provider argument unchanged for both inventories.
internal sealed class SqlTestDatabase
{
    internal const string Variable = "ROUTE66_SQLSERVER_CONNECTION_STRING";
    private const string Prefix = "ROUTE66_LIVE_SQL";
    private static readonly Lazy<SqlTestDatabase?> Database = new(() => Read(Environment.GetEnvironmentVariable));
    private readonly string _settings;
    private readonly Func<LiveAccessToken>? _renew;
    private readonly Func<SqlAuthenticationParameters, CancellationToken, Task<SqlAuthenticationToken>>? _callback;

    private SqlTestDatabase(string settings, Func<LiveAccessToken>? renew = null)
    {
        _settings = settings;
        _renew = renew;
        // SqlClient uses delegate identity as part of the connection pool key.
        if (renew is not null) _callback = (parameters, cancellation) => AcquireAsync(parameters.Resource, cancellation);
    }

    internal static string? Settings(string variable) =>
        variable == Variable ? Database.Value?._settings : Environment.GetEnvironmentVariable(variable);

    internal static SqlConnection Connect() =>
        (Database.Value ?? throw new InvalidOperationException("SQL Server tests require a configured target.")).CreateConnection();

    internal static SqlTestDatabase? Read(Func<string, string?> read, Func<DateTimeOffset>? clock = null)
    {
        var local = read(Variable);
        var server = read(Prefix + "_SERVER");
        var database = read(Prefix + "_DATABASE");
        if (server is null && database is null && !LiveAccessToken.Configured(Prefix, read))
            return string.IsNullOrWhiteSpace(local) ? null : new SqlTestDatabase(local);

        if (local is not null || server is null || !Regex.IsMatch(server, @"\Aroute66-sql-[0-9a-f]{20}\.database\.windows\.net\z")
            || database != "route66_tests")
            throw new InvalidOperationException("Invalid or ambiguous Azure SQL test target.");

        var initial = LiveAccessToken.Read(Prefix, read, clock);
        var identity = (initial.Principal, initial.ClientId, initial.TenantId);
        var settings = new SqlConnectionStringBuilder
        {
            DataSource = $"tcp:{server},1433",
            InitialCatalog = database,
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = false,
            ConnectTimeout = 15
        };
        return new SqlTestDatabase(settings.ConnectionString, () =>
        {
            var token = LiveAccessToken.Read(Prefix, read, clock);
            if ((token.Principal, token.ClientId, token.TenantId) != identity
                || read(Prefix + "_SERVER") != server || read(Prefix + "_DATABASE") != database || read(Variable) is not null)
                throw new InvalidOperationException("The Azure SQL deployment or identity changed.");
            return token;
        });
    }

    internal SqlConnection CreateConnection()
    {
        // A pooled physical connection need not invoke AccessTokenCallback again.
        // Fail before checkout if the scoped handoff expired or changed identity.
        if (_renew is null) return new SqlConnection(_settings);
        _ = _renew().ExpiresOn;
        return new SqlConnection(_settings) { AccessTokenCallback = _callback };
    }

    internal Task<SqlAuthenticationToken> AcquireAsync(string resource, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (_renew is null || resource is not ("https://database.windows.net" or "https://database.windows.net/"))
            throw new InvalidOperationException("Unexpected Azure SQL token audience.");
        var token = _renew();
        return Task.FromResult(new SqlAuthenticationToken(token.Value, token.ExpiresOn));
    }
}
