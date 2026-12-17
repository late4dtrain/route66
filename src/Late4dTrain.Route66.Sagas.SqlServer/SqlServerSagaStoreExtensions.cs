using System;
using Late4dTrain.Route66.Sagas.SqlServer;
using Microsoft.Data.SqlClient;

namespace Late4dTrain.Route66.DependencyInjection;

public static class SqlServerSagaStoreExtensions
{
    /// <summary>Read the selected store's settings from Sagas:Store and apply code overrides.</summary>
    public static SagaStoreBuilder UseSqlServerStore(this Route66SagaOptions options, Action<SqlServerSagaStoreOptions>? configure = null)
    {
        var settings = new SqlServerSagaStoreOptions
        {
            UseExactKeys = options.StoreConfiguration?.GetOptionalFlag("UseExactKeys") ?? false
        };
        options.BindStoreSettings(settings, "ConnectionString", "Schema", "TableName", "EnsureCreated", "UseExactKeys");
        return Register(options, settings, configure);
    }

    /// <summary>Configure the store in code.</summary>
    public static SagaStoreBuilder UseSqlServerStore(this Route66SagaOptions options, string connectionString,
        Action<SqlServerSagaStoreOptions>? configure = null) =>
        Register(options, new SqlServerSagaStoreOptions { ConnectionString = connectionString }, configure);

    /// <summary>Each call transfers a fresh connection to the store, which disposes it after the operation.</summary>
    public static SagaStoreBuilder UseSqlServerStore(this Route66SagaOptions options, Func<SqlConnection> connectionFactory,
        Action<SqlServerSagaStoreOptions>? configure = null)
    {
        if (connectionFactory is null)
        {
            throw new ArgumentNullException(nameof(connectionFactory));
        }

        return Register(options, new SqlServerSagaStoreOptions(), configure, _ => connectionFactory());
    }

    /// <summary>Resolve singleton dependencies from the provider when creating a fresh connection.</summary>
    public static SagaStoreBuilder UseSqlServerStore(this Route66SagaOptions options, Func<IServiceProvider, SqlConnection> connectionFactory,
        Action<SqlServerSagaStoreOptions>? configure = null) =>
        Register(options, new SqlServerSagaStoreOptions(), configure, connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory)));

    private static SagaStoreBuilder Register(Route66SagaOptions options, SqlServerSagaStoreOptions settings,
        Action<SqlServerSagaStoreOptions>? configure, Func<IServiceProvider, SqlConnection>? factory = null)
    {
        configure?.Invoke(settings);
        var snapshot = settings.Snapshot(factory is not null, options.StoreConfiguration?.Path ?? "Sagas:Store");
        var store = options.UseStore(provider => new SqlServerSagaStateStore(snapshot, factory is null ? null : () => factory(provider)));
        return snapshot.EnsureCreated ? store.EnsureCreated() : store;
    }
}
