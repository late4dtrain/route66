using System;
using Late4dTrain.Route66.Sagas.AzureTableStorage;

namespace Late4dTrain.Route66.DependencyInjection;

public static class AzureTableSagaStoreExtensions
{
    // Keeps saga state in an Azure Storage table, by default Route66Sagas. Create it first, or call EnsureCreated() on the
    // result to have it created at startup.
    public static SagaStoreBuilder UseAzureTableStore(this Route66SagaOptions options, string connectionString, Action<AzureTableSagaStoreOptions>? configure = null)
    {
        var storeOptions = new AzureTableSagaStoreOptions { ConnectionString = connectionString };
        configure?.Invoke(storeOptions);

        return options.UseStore(_ => new AzureTableSagaStateStore(storeOptions));
    }

    // Reads the store's settings from the AzureTables section of the sagas' configuration, e.g. Route66:Sagas:AzureTables:
    // ConnectionString (required), TableName and EnsureCreated. configure can change them in code.
    public static SagaStoreBuilder UseAzureTableStore(this Route66SagaOptions options, Action<AzureTableSagaStoreOptions>? configure = null)
    {
        var storeOptions = new AzureTableSagaStoreOptions();
        var ensureCreated = options.BindStoreSettings("AzureTables", storeOptions, "TableName");
        configure?.Invoke(storeOptions);

        var store = options.UseStore(_ => new AzureTableSagaStateStore(storeOptions));
        return ensureCreated ? store.EnsureCreated() : store;
    }
}
