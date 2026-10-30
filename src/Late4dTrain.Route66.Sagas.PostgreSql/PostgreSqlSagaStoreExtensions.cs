using System;
using Late4dTrain.Route66.Sagas.PostgreSql;

namespace Late4dTrain.Route66.DependencyInjection;

public static class PostgreSqlSagaStoreExtensions
{
    // Keeps saga state in a PostgreSQL table, by default "public"."route66_sagas". Create it first; see
    // PostgreSqlSagaStateStore.GetCreateTableScript.
    public static void UsePostgreSqlStore(this Route66SagaOptions options, string connectionString, Action<PostgreSqlSagaStoreOptions>? configure = null)
    {
        var storeOptions = new PostgreSqlSagaStoreOptions { ConnectionString = connectionString };
        configure?.Invoke(storeOptions);

        options.UseStore(_ => new PostgreSqlSagaStateStore(storeOptions));
    }
}
