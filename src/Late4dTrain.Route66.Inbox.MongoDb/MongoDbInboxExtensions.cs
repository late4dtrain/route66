using Late4dTrain.Route66.Inbox.MongoDb;
using Microsoft.Extensions.Configuration;
using MongoDB.Driver;

namespace Late4dTrain.Route66.DependencyInjection;

public static class MongoDbInboxExtensions
{
    /// <summary>Read the selected store's settings from Inbox:Store and apply code overrides.</summary>
    public static HandlerStoreBuilder UseMongoDbStore(this Route66InboxOptions options, Action<MongoDbInboxStoreOptions>? configure = null)
    {
        var settings = new MongoDbInboxStoreOptions();
        var section = options.StoreConfiguration
            ?? throw new InvalidOperationException("Inbox:Store requires configuration, a connection string or a database.");
        section.EnsureOnlyKnownSettings("ConnectionString", "DatabaseName", "CollectionName", "EnsureCreated", "ReservationDomain");
        section.Bind(settings);
        return Register(options, settings, configure);
    }

    /// <summary>Configure the store in code.</summary>
    public static HandlerStoreBuilder UseMongoDbStore(this Route66InboxOptions options, string connectionString,
        Action<MongoDbInboxStoreOptions>? configure = null) =>
        Register(options, new MongoDbInboxStoreOptions { ConnectionString = connectionString }, configure);

    /// <summary>Use the supplied database without taking ownership of its client.</summary>
    public static HandlerStoreBuilder UseMongoDbStore(this Route66InboxOptions options, IMongoDatabase database,
        Action<MongoDbInboxStoreOptions>? configure = null)
    {
        if (database is null)
        {
            throw new ArgumentNullException(nameof(database));
        }

        return Register(options, new MongoDbInboxStoreOptions { DatabaseName = database.DatabaseNamespace.DatabaseName }, configure, database);
    }

    private static HandlerStoreBuilder Register(Route66InboxOptions options, MongoDbInboxStoreOptions settings,
        Action<MongoDbInboxStoreOptions>? configure, IMongoDatabase? database = null)
    {
        configure?.Invoke(settings);
        var snapshot = settings.Snapshot(database?.DatabaseNamespace.DatabaseName, (options.StoreConfiguration as IConfigurationSection)?.Path ?? "Inbox:Store");
        var store = options.UseStore(_ => new MongoDbInboxStore(snapshot, database));
        options.AddSession<IMongoDbInboxSession, MongoDbInboxSession>();
        return snapshot.EnsureCreated ? store.EnsureCreated() : store;
    }
}
