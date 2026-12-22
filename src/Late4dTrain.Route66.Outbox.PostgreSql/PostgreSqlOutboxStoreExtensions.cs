using System.Data.Common;
using Late4dTrain.Route66.Outbox.PostgreSql;
using Late4dTrain.Route66.Relational;
using Microsoft.Extensions.Configuration;

namespace Late4dTrain.Route66.DependencyInjection;

public static class PostgreSqlOutboxStoreExtensions
{
    public static HandlerStoreBuilder UsePostgreSqlStore(this Route66OutboxOptions options,
        Action<PostgreSqlOutboxStoreOptions>? configure = null)
    {
        var settings = ReceiptRegistration.Bind<PostgreSqlOutboxStoreOptions>(options.StoreConfiguration, "Outbox:Store");
        return Register(options, settings, configure);
    }

    public static HandlerStoreBuilder UsePostgreSqlStore(this Route66OutboxOptions options,
        string connectionString, Action<PostgreSqlOutboxStoreOptions>? configure = null) =>
        Register(options, new PostgreSqlOutboxStoreOptions { ConnectionString = connectionString }, configure);

    public static HandlerStoreBuilder UsePostgreSqlStore(this Route66OutboxOptions options,
        Func<DbConnection> factory, Action<PostgreSqlOutboxStoreOptions>? configure = null)
    {
        if (factory is null)
        {
            throw new ArgumentNullException(nameof(factory));
        }

        return options.UsePostgreSqlStore(_ => factory(), configure);
    }

    public static HandlerStoreBuilder UsePostgreSqlStore(this Route66OutboxOptions options,
        Func<IServiceProvider, DbConnection> factory, Action<PostgreSqlOutboxStoreOptions>? configure = null) =>
        Register(options, new PostgreSqlOutboxStoreOptions(), configure, factory ?? throw new ArgumentNullException(nameof(factory)));

    private static HandlerStoreBuilder Register(Route66OutboxOptions options, PostgreSqlOutboxStoreOptions settings,
        Action<PostgreSqlOutboxStoreOptions>? configure, Func<IServiceProvider, DbConnection>? factory = null)
    {
        configure?.Invoke(settings);
        var path = (options.StoreConfiguration as IConfigurationSection)?.Path ?? "Outbox:Store";
        var names = settings.GetNames(path);
        var selectFactory = ReceiptRegistration.SelectFactory(settings.ConnectionString, path, factory);
        var builder = options.UseStore(provider => new PostgreSqlOutboxStore(selectFactory(provider), names));
        return settings.EnsureCreated ? builder.EnsureCreated() : builder;
    }
}
