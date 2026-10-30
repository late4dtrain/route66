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
}
