using System.Data;
using System.Net;
using System.Net.Sockets;
using Late4dTrain.Route66.Testing;
using Microsoft.Data.SqlClient;

// Trusted checkout only. The caller validates the issued token, recipient, tenant,
// principal, client, deployment and audience before launching each separate process.
try
{
    if (args is not [("setup" or "runtime" or "schema")]) return 1;
    var mode = args[0];
    var expectedIp = Environment.GetEnvironmentVariable("ROUTE66_LIVE_SQL_EXPECTED_IPV4");
    if (!IPAddress.TryParse(expectedIp, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
        ip.ToString() != expectedIp) return 1;
    var identity = LiveAccessToken.Read("ROUTE66_LIVE_SQL");
    var sql = mode switch
    {
        "setup" => Probe.Setup(identity.ClientId,
            Guid.ParseExact(Environment.GetEnvironmentVariable("ROUTE66_LIVE_SQL_RUNTIME_CLIENT_ID")!, "D"),
            Guid.ParseExact(Environment.GetEnvironmentVariable("ROUTE66_LIVE_SQL_SCHEMA_CLIENT_ID")!, "D")),
        "schema" => Probe.CheckUser + Probe.Schema,
        _ => Probe.CheckUser + Probe.Runtime
    };
    var remaining = identity.ExpiresOn - DateTimeOffset.UtcNow - TimeSpan.FromSeconds(90);
    if (remaining <= TimeSpan.Zero) return 1;
    var limit = TimeSpan.FromMinutes(3);
    using var deadline = new CancellationTokenSource(remaining < limit ? remaining : limit);
    for (var attempt = 0; ; attempt++)
    {
        try
        {
            await using var connection = SqlTestDatabase.Connect();
            var host = Environment.GetEnvironmentVariable("ROUTE66_LIVE_SQL_SERVER")!;
            await connection.OpenAsync(deadline.Token);
            await using var command = new SqlCommand(Probe.CheckTarget + sql, connection);
            command.Parameters.Add("@host", SqlDbType.NVarChar, 128).Value = host;
            command.Parameters.Add("@server", SqlDbType.NVarChar, 128).Value = host.Split('.')[0];
            command.Parameters.Add("@expectedIp", SqlDbType.VarChar, 48).Value = expectedIp;
            command.Parameters.Add("@username", SqlDbType.NVarChar, 128).Value = $"route66_{mode}";
            command.Parameters.Add("@client", SqlDbType.UniqueIdentifier).Value = identity.ClientId;
            await command.ExecuteNonQueryAsync(deadline.Token);
            Console.WriteLine($"Azure SQL {mode} verified.");
            return 0;
        }
        catch (SqlException ex) when (attempt < 11 && ex.Number is -2 or 4060 or 18456 or 40197 or 40501 or 40613 or 40615)
        {
            // Wait for firewall, provisioning or identity propagation. An unexpected
            // database, SID, grant or successful forbidden operation is terminal.
            await Task.Delay(TimeSpan.FromSeconds(5), deadline.Token);
        }
    }
}
catch (Exception)
{
    // SQL diagnostics can contain server, database and principal information.
    Console.Error.WriteLine("Azure SQL readiness or permission check failed.");
    return 1;
}
