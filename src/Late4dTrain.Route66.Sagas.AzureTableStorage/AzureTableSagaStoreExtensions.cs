using System;
using Azure.Core;
using Late4dTrain.Route66.Sagas.AzureTableStorage;

namespace Late4dTrain.Route66.DependencyInjection;

public static class AzureTableSagaStoreExtensions
{
    /// <summary>Read the selected store's settings from Sagas:Store and apply code overrides.</summary>
    public static SagaStoreBuilder UseAzureTableStorageStore(this Route66SagaOptions options, Action<AzureTableSagaStoreOptions>? configure = null)
    {
        var settings = new AzureTableSagaStoreOptions();
        options.BindStoreSettings(settings, "ConnectionString", "Endpoint", "TableName", "EnsureCreated");
        return Register(options, settings, configure);
    }

    /// <summary>Configure the store in code.</summary>
    public static SagaStoreBuilder UseAzureTableStorageStore(this Route66SagaOptions options, string connectionString,
        Action<AzureTableSagaStoreOptions>? configure = null) =>
        Register(options, new AzureTableSagaStoreOptions { ConnectionString = connectionString }, configure);

    /// <summary>Use an HTTPS Table service endpoint and an application-owned data credential.</summary>
    public static SagaStoreBuilder UseAzureTableStorageStore(this Route66SagaOptions options, Uri endpoint,
        TokenCredential credential, Action<AzureTableSagaStoreOptions>? configure = null) =>
        Register(options, new AzureTableSagaStoreOptions
        {
            Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint)),
            Credential = credential ?? throw new ArgumentNullException(nameof(credential))
        }, configure);

    private static SagaStoreBuilder Register(Route66SagaOptions options, AzureTableSagaStoreOptions settings,
        Action<AzureTableSagaStoreOptions>? configure)
    {
        configure?.Invoke(settings);
        var snapshot = settings.Snapshot(options.StoreConfiguration?.Path ?? "Sagas:Store");
        var store = options.UseStore(_ => new AzureTableSagaStateStore(snapshot));
        return snapshot.EnsureCreated ? store.EnsureCreated() : store;
    }
}
