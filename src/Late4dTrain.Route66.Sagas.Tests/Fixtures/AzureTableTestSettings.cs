using System.Text.RegularExpressions;
using Azure.Data.Tables;
using Late4dTrain.Route66.Sagas.AzureTableStorage;
using Late4dTrain.Route66.Testing;

namespace Late4dTrain.Route66.Sagas.Tests.Fixtures;

internal static class AzureTableTestSettings
{
    private const string Prefix = "ROUTE66_LIVE_TABLES";

    // One deployment per test process. Concurrent fixtures share both success and failure.
    private static readonly Lazy<Task<AzureTableSagaStoreOptions>> Ready = new(() => PrepareAsync(Options("Route66SagasTests")));

    public static AzureTableSagaStoreOptions ForIntegration(string name)
    {
        var settings = Ready.Value.GetAwaiter().GetResult();
        return new AzureTableSagaStoreOptions
        {
            TableName = name,
            ConnectionString = settings.ConnectionString,
            Endpoint = settings.Endpoint,
            Credential = settings.Credential
        };
    }

    internal static async Task<AzureTableSagaStoreOptions> PrepareAsync(AzureTableSagaStoreOptions settings,
        TableClientOptions? options = null)
    {
        if (settings.Endpoint is not null)
        {
            var credential = (LiveAzureCredential)settings.Credential!;
            var service = new TableServiceClient(settings.Endpoint, credential, options ?? new TableClientOptions());
            await credential.WaitForReadAccessAsync(ct => service.QueryAsync(maxPerPage: 1, cancellationToken: ct))
                .ConfigureAwait(false);
        }
        return settings;
    }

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
