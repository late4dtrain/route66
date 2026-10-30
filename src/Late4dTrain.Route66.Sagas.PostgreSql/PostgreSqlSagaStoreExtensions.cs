using System;
using Late4dTrain.Route66.Sagas.PostgreSql;

namespace Late4dTrain.Route66.DependencyInjection;

public static class PostgreSqlSagaStoreExtensions
{
    // Keeps saga state in a PostgreSQL table, by default "public"."route66_sagas". Create it first (see
    // PostgreSqlSagaStateStore.GetCreateTableScript), or call EnsureCreated() on the result to have it created at startup.
    public static SagaStoreBuilder UsePostgreSqlStore(this Route66SagaOptions options, string connectionString, Action<PostgreSqlSagaStoreOptions>? configure = null)
    {
        var storeOptions = new PostgreSqlSagaStoreOptions { ConnectionString = connectionString };
        configure?.Invoke(storeOptions);

        return options.UseStore(_ => new PostgreSqlSagaStateStore(storeOptions));
    }

    // Reads the store's settings from the PostgreSql section of the sagas' configuration, e.g. Route66:Sagas:PostgreSql:
    // ConnectionString (required), Schema, TableName and EnsureCreated. configure can change them in code.
    public static SagaStoreBuilder UsePostgreSqlStore(this Route66SagaOptions options, Action<PostgreSqlSagaStoreOptions>? configure = null)
    {
        var storeOptions = new PostgreSqlSagaStoreOptions();
        var ensureCreated = options.BindStoreSettings("PostgreSql", storeOptions, "Schema", "TableName");
        configure?.Invoke(storeOptions);

        var store = options.UseStore(_ => new PostgreSqlSagaStateStore(storeOptions));
        return ensureCreated ? store.EnsureCreated() : store;
    }
}
