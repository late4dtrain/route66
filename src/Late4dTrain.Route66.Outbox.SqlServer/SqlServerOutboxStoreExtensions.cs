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
        var section = options.StoreConfiguration
            ?? throw new InvalidOperationException("Outbox:Store requires configuration or an explicit connection.");
        section.EnsureOnlyKnownSettings("ConnectionString", "Schema", "TableName", "EnsureCreated");
        var settings = new SqlServerOutboxStoreOptions();
        section.Bind(settings);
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
        var names = new ReceiptDialect(settings.Schema, settings.TableName, path);
        HandlerStoreBuilder builder;
        if (factory is null)
        {
            var open = ReceiptDialect.CreateFactory(settings.ConnectionString, path);
            builder = options.UseStore(_ => new SqlServerOutboxStore(open, names));
        }
        else
        {
            if (settings.ConnectionString is not null)
            {
                throw new InvalidOperationException($"A connection factory conflicts with {path}:ConnectionString.");
            }

            builder = options.UseStore(provider => new SqlServerOutboxStore(() => factory(provider), names));
        }

        return settings.EnsureCreated ? builder.EnsureCreated() : builder;
    }
}
