using System;
using Late4dTrain.Route66.Sagas.MongoDb;

namespace Late4dTrain.Route66.DependencyInjection;

public static class MongoDbSagaStoreExtensions
{
    // Keeps saga state in a MongoDB collection, by default route66.route66_sagas. MongoDB creates it on first use.
    public static SagaStoreBuilder UseMongoDbStore(this Route66SagaOptions options, string connectionString, Action<MongoDbSagaStoreOptions>? configure = null)
    {
        var storeOptions = new MongoDbSagaStoreOptions { ConnectionString = connectionString };
        configure?.Invoke(storeOptions);

        return options.UseStore(_ => new MongoDbSagaStateStore(storeOptions));
    }

    // Reads the store's settings from the MongoDb section of the sagas' configuration, e.g. Route66:Sagas:MongoDb:
    // ConnectionString (required), DatabaseName, CollectionName and EnsureCreated. configure can change them in code.
    public static SagaStoreBuilder UseMongoDbStore(this Route66SagaOptions options, Action<MongoDbSagaStoreOptions>? configure = null)
    {
        var storeOptions = new MongoDbSagaStoreOptions();
        var ensureCreated = options.BindStoreSettings("MongoDb", storeOptions, "DatabaseName", "CollectionName");
        configure?.Invoke(storeOptions);

        var store = options.UseStore(_ => new MongoDbSagaStateStore(storeOptions));
        return ensureCreated ? store.EnsureCreated() : store;
    }
}
