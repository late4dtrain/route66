using System.Text.RegularExpressions;
using Late4dTrain.Route66.Sagas.AzureTableStorage;
using Late4dTrain.Route66.Testing;

namespace Late4dTrain.Route66.Sagas.Tests.Fixtures;

internal static class AzureTableTestSettings
{
    private const string Prefix = "ROUTE66_LIVE_TABLES";

    public static string? Unavailable => IsLive(Environment.GetEnvironmentVariable)
        ? null
        : DurableStores.Unavailable(DurableStores.AzureTablesVariable, "Azure Table Storage");

    private static bool IsLive(Func<string, string?> read) =>
        read(Prefix + "_ENDPOINT") is not null || LiveAccessToken.Configured(Prefix, read);

    public static AzureTableSagaStoreOptions Options(string name, Func<string, string?>? read = null)
    {
        read ??= Environment.GetEnvironmentVariable;
        var local = read(DurableStores.AzureTablesVariable);
        if (!IsLive(read))
            return new AzureTableSagaStoreOptions { TableName = name, ConnectionString = local ?? string.Empty };

        var endpoint = read(Prefix + "_ENDPOINT");
        if (local is not null || endpoint is null ||
            !Regex.IsMatch(endpoint, @"\Ahttps://r66t[0-9a-f]{20}\.table\.core\.windows\.net/?\z"))
            throw new InvalidOperationException("The live table tests require a single deployment endpoint.");
        return new AzureTableSagaStoreOptions
        {
            TableName = name,
            Endpoint = new Uri(endpoint),
            Credential = new LiveAzureCredential(LiveAccessToken.Read(Prefix, read), "https://storage.azure.com/.default")
        };
    }
}
