using System;
using Late4dTrain.Route66.Sagas.MongoDb;
using MongoDB.Driver;

namespace Late4dTrain.Route66.DependencyInjection;

public static class MongoDbSagaStoreExtensions
{
    /// <summary>Read the selected store's settings from Sagas:Store and apply code overrides.</summary>
    public static SagaStoreBuilder UseMongoDbStore(this Route66SagaOptions options, Action<MongoDbSagaStoreOptions>? configure = null)
    {
        var settings = new MongoDbSagaStoreOptions();
        options.BindStoreSettings(settings, "ConnectionString", "DatabaseName", "CollectionName", "EnsureCreated");
        return Register(options, settings, configure);
    }

    /// <summary>Configure the store in code.</summary>
    public static SagaStoreBuilder UseMongoDbStore(this Route66SagaOptions options, string connectionString,
        Action<MongoDbSagaStoreOptions>? configure = null) =>
        Register(options, new MongoDbSagaStoreOptions { ConnectionString = connectionString }, configure);

    /// <summary>Use the supplied database without taking ownership of its client.</summary>
    public static SagaStoreBuilder UseMongoDbStore(this Route66SagaOptions options, IMongoDatabase database,
        Action<MongoDbSagaStoreOptions>? configure = null)
    {
        if (database is null)
        {
            throw new ArgumentNullException(nameof(database));
        }

        return Register(options, new MongoDbSagaStoreOptions { DatabaseName = database.DatabaseNamespace.DatabaseName }, configure, database);
    }

    private static SagaStoreBuilder Register(Route66SagaOptions options, MongoDbSagaStoreOptions settings,
        Action<MongoDbSagaStoreOptions>? configure, IMongoDatabase? database = null)
    {
        configure?.Invoke(settings);
        var snapshot = settings.Snapshot(database?.DatabaseNamespace.DatabaseName, options.StoreConfiguration?.Path ?? "Sagas:Store");
        var store = options.UseStore(_ => new MongoDbSagaStateStore(snapshot, database));
        return snapshot.EnsureCreated ? store.EnsureCreated() : store;
    }
}
