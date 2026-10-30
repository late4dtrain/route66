using System;
using Late4dTrain.Route66.Sagas.AzureTableStorage;

namespace Late4dTrain.Route66.DependencyInjection;

public static class AzureTableSagaStoreExtensions
{
    // Keeps saga state in an Azure Storage table, by default Route66Sagas. Create it first; see
    // AzureTableSagaStateStore.CreateTableIfNotExistsAsync.
    public static void UseAzureTableStore(this Route66SagaOptions options, string connectionString, Action<AzureTableSagaStoreOptions>? configure = null)
    {
        var storeOptions = new AzureTableSagaStoreOptions { ConnectionString = connectionString };
        configure?.Invoke(storeOptions);

        options.UseStore(_ => new AzureTableSagaStateStore(storeOptions));
    }
}
