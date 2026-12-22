using System.Data.Common;
using Late4dTrain.Route66.Outbox.SqlServer;
using Late4dTrain.Route66.Relational;
using Microsoft.Extensions.Configuration;

namespace Late4dTrain.Route66.DependencyInjection;

public static class SqlServerOutboxStoreExtensions
{
    public static HandlerStoreBuilder UseSqlServerStore(this Route66OutboxOptions options,
        Action<SqlServerOutboxStoreOptions>? configure = null)
    {
        var settings = ReceiptRegistration.Bind<SqlServerOutboxStoreOptions>(options.StoreConfiguration, "Outbox:Store");
        return Register(options, settings, configure);
    }

    public static HandlerStoreBuilder UseSqlServerStore(this Route66OutboxOptions options,
        string connectionString, Action<SqlServerOutboxStoreOptions>? configure = null) =>
        Register(options, new SqlServerOutboxStoreOptions { ConnectionString = connectionString }, configure);

    public static HandlerStoreBuilder UseSqlServerStore(this Route66OutboxOptions options,
        Func<DbConnection> factory, Action<SqlServerOutboxStoreOptions>? configure = null)
    {
        if (factory is null)
        {
            throw new ArgumentNullException(nameof(factory));
        }

        return options.UseSqlServerStore(_ => factory(), configure);
    }

    public static HandlerStoreBuilder UseSqlServerStore(this Route66OutboxOptions options,
        Func<IServiceProvider, DbConnection> factory, Action<SqlServerOutboxStoreOptions>? configure = null) =>
        Register(options, new SqlServerOutboxStoreOptions(), configure, factory ?? throw new ArgumentNullException(nameof(factory)));

    private static HandlerStoreBuilder Register(Route66OutboxOptions options, SqlServerOutboxStoreOptions settings,
        Action<SqlServerOutboxStoreOptions>? configure, Func<IServiceProvider, DbConnection>? factory = null)
    {
        configure?.Invoke(settings);
        var path = (options.StoreConfiguration as IConfigurationSection)?.Path ?? "Outbox:Store";
        var names = settings.GetNames(path);
        var selectFactory = ReceiptRegistration.SelectFactory(settings.ConnectionString, path, factory);
        var builder = options.UseStore(provider => new SqlServerOutboxStore(selectFactory(provider), names));
        return settings.EnsureCreated ? builder.EnsureCreated() : builder;
    }
}
