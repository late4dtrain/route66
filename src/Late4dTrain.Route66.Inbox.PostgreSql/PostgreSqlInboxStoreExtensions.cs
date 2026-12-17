using System.Data.Common;
using Late4dTrain.Route66.Inbox.PostgreSql;
using Late4dTrain.Route66.Relational;
using Microsoft.Extensions.Configuration;

namespace Late4dTrain.Route66.DependencyInjection;

public static class PostgreSqlInboxStoreExtensions
{
    public static HandlerStoreBuilder UsePostgreSqlStore(this Route66InboxOptions options,
        Action<PostgreSqlInboxStoreOptions>? configure = null)
    {
        var section = options.StoreConfiguration
            ?? throw new InvalidOperationException("Inbox:Store requires configuration or an explicit connection.");
        section.EnsureOnlyKnownSettings("ConnectionString", "Schema", "TableName", "EnsureCreated");
        var settings = new PostgreSqlInboxStoreOptions();
        section.Bind(settings);
        return Register(options, settings, configure);
    }

    public static HandlerStoreBuilder UsePostgreSqlStore(this Route66InboxOptions options,
        string connectionString, Action<PostgreSqlInboxStoreOptions>? configure = null) =>
        Register(options, new PostgreSqlInboxStoreOptions { ConnectionString = connectionString }, configure);

    public static HandlerStoreBuilder UsePostgreSqlStore(this Route66InboxOptions options,
        Func<DbConnection> factory, Action<PostgreSqlInboxStoreOptions>? configure = null)
    {
        if (factory is null)
        {
            throw new ArgumentNullException(nameof(factory));
        }

        return options.UsePostgreSqlStore(_ => factory(), configure);
    }

    public static HandlerStoreBuilder UsePostgreSqlStore(this Route66InboxOptions options,
        Func<IServiceProvider, DbConnection> factory, Action<PostgreSqlInboxStoreOptions>? configure = null) =>
        Register(options, new PostgreSqlInboxStoreOptions(), configure, factory ?? throw new ArgumentNullException(nameof(factory)));

    private static HandlerStoreBuilder Register(Route66InboxOptions options, PostgreSqlInboxStoreOptions settings,
        Action<PostgreSqlInboxStoreOptions>? configure, Func<IServiceProvider, DbConnection>? factory = null)
    {
        configure?.Invoke(settings);
        var path = (options.StoreConfiguration as IConfigurationSection)?.Path ?? "Inbox:Store";
        var names = new ReceiptDialect(settings.Schema, settings.TableName, path);
        HandlerStoreBuilder builder;
        if (factory is null)
        {
            var open = ReceiptDialect.CreateFactory(settings.ConnectionString, path);
            builder = options.UseStore(_ => new PostgreSqlInboxStore(open, names));
        }
        else
        {
            if (settings.ConnectionString is not null)
            {
                throw new InvalidOperationException($"A connection factory conflicts with {path}:ConnectionString.");
            }

            builder = options.UseStore(provider => new PostgreSqlInboxStore(() => factory(provider), names));
        }

        return settings.EnsureCreated ? builder.EnsureCreated() : builder;
    }
}
