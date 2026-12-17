using System;
using Late4dTrain.Route66.Sagas.PostgreSql;
using Npgsql;

namespace Late4dTrain.Route66.DependencyInjection;

public static class PostgreSqlSagaStoreExtensions
{
    /// <summary>Read the selected store's settings from Sagas:Store and apply code overrides.</summary>
    public static SagaStoreBuilder UsePostgreSqlStore(this Route66SagaOptions options, Action<PostgreSqlSagaStoreOptions>? configure = null)
    {
        var settings = new PostgreSqlSagaStoreOptions();
        options.BindStoreSettings(settings, "ConnectionString", "Schema", "TableName", "EnsureCreated");
        return Register(options, settings, configure);
    }

    /// <summary>Configure the store in code.</summary>
    public static SagaStoreBuilder UsePostgreSqlStore(this Route66SagaOptions options, string connectionString,
        Action<PostgreSqlSagaStoreOptions>? configure = null) =>
        Register(options, new PostgreSqlSagaStoreOptions { ConnectionString = connectionString }, configure);

    /// <summary>Each call transfers a fresh connection to the store, which disposes it after the operation.</summary>
    public static SagaStoreBuilder UsePostgreSqlStore(this Route66SagaOptions options, Func<NpgsqlConnection> connectionFactory,
        Action<PostgreSqlSagaStoreOptions>? configure = null)
    {
        if (connectionFactory is null)
        {
            throw new ArgumentNullException(nameof(connectionFactory));
        }

        return Register(options, new PostgreSqlSagaStoreOptions(), configure, _ => connectionFactory());
    }

    /// <summary>Resolve singleton dependencies from the provider when creating a fresh connection.</summary>
    public static SagaStoreBuilder UsePostgreSqlStore(this Route66SagaOptions options, Func<IServiceProvider, NpgsqlConnection> connectionFactory,
        Action<PostgreSqlSagaStoreOptions>? configure = null) =>
        Register(options, new PostgreSqlSagaStoreOptions(), configure, connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory)));

    private static SagaStoreBuilder Register(Route66SagaOptions options, PostgreSqlSagaStoreOptions settings,
        Action<PostgreSqlSagaStoreOptions>? configure, Func<IServiceProvider, NpgsqlConnection>? factory = null)
    {
        configure?.Invoke(settings);
        var snapshot = settings.Snapshot(factory is not null, options.StoreConfiguration?.Path ?? "Sagas:Store");
        var store = options.UseStore(provider => new PostgreSqlSagaStateStore(snapshot, factory is null ? null : () => factory(provider)));
        return snapshot.EnsureCreated ? store.EnsureCreated() : store;
    }
}
