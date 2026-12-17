using Late4dTrain.Route66.Outbox.MongoDb;
using Microsoft.Extensions.Configuration;
using MongoDB.Driver;

namespace Late4dTrain.Route66.DependencyInjection;

public static class MongoDbOutboxExtensions
{
    /// <summary>Read the selected store's settings from Outbox:Store and apply code overrides.</summary>
    public static HandlerStoreBuilder UseMongoDbStore(this Route66OutboxOptions options, Action<MongoDbOutboxStoreOptions>? configure = null)
    {
        var settings = new MongoDbOutboxStoreOptions();
        var section = options.StoreConfiguration
            ?? throw new InvalidOperationException("Outbox:Store requires configuration, a connection string or a database.");
        section.EnsureOnlyKnownSettings("ConnectionString", "DatabaseName", "CollectionName", "EnsureCreated", "ReservationDomain");
        section.Bind(settings);
        return Register(options, settings, configure);
    }

    /// <summary>Configure the store in code.</summary>
    public static HandlerStoreBuilder UseMongoDbStore(this Route66OutboxOptions options, string connectionString,
        Action<MongoDbOutboxStoreOptions>? configure = null) =>
        Register(options, new MongoDbOutboxStoreOptions { ConnectionString = connectionString }, configure);

    /// <summary>Use the supplied database without taking ownership of its client.</summary>
    public static HandlerStoreBuilder UseMongoDbStore(this Route66OutboxOptions options, IMongoDatabase database,
        Action<MongoDbOutboxStoreOptions>? configure = null)
    {
        if (database is null)
        {
            throw new ArgumentNullException(nameof(database));
        }

        return Register(options, new MongoDbOutboxStoreOptions { DatabaseName = database.DatabaseNamespace.DatabaseName }, configure, database);
    }

    private static HandlerStoreBuilder Register(Route66OutboxOptions options, MongoDbOutboxStoreOptions settings,
        Action<MongoDbOutboxStoreOptions>? configure, IMongoDatabase? database = null)
    {
        configure?.Invoke(settings);
        var snapshot = settings.Snapshot(database?.DatabaseNamespace.DatabaseName, (options.StoreConfiguration as IConfigurationSection)?.Path ?? "Outbox:Store");
        var store = options.UseStore(_ => new MongoDbOutboxStore(snapshot, database));
        options.AddSession<IMongoDbOutboxSession, MongoDbOutboxSession>();
        return snapshot.EnsureCreated ? store.EnsureCreated() : store;
    }
}
