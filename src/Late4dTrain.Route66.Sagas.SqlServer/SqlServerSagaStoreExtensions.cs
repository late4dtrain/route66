using System;
using Late4dTrain.Route66.Sagas.SqlServer;

namespace Late4dTrain.Route66.DependencyInjection;

public static class SqlServerSagaStoreExtensions
{
    // Keeps saga state in a SQL Server table, by default [dbo].[Route66Sagas]. Create it first (see
    // SqlServerSagaStateStore.GetCreateTableScript), or call EnsureCreated() on the result to have it created at startup.
    public static SagaStoreBuilder UseSqlServerStore(this Route66SagaOptions options, string connectionString, Action<SqlServerSagaStoreOptions>? configure = null)
    {
        var storeOptions = new SqlServerSagaStoreOptions { ConnectionString = connectionString };
        configure?.Invoke(storeOptions);

        return options.UseStore(_ => new SqlServerSagaStateStore(storeOptions));
    }

    // Reads the store's settings from the SqlServer section of the sagas' configuration, e.g. Route66:Sagas:SqlServer:
    // ConnectionString (required), Schema, TableName and EnsureCreated. configure can change them in code.
    public static SagaStoreBuilder UseSqlServerStore(this Route66SagaOptions options, Action<SqlServerSagaStoreOptions>? configure = null)
    {
        var storeOptions = new SqlServerSagaStoreOptions();
        var ensureCreated = options.BindStoreSettings("SqlServer", storeOptions, "Schema", "TableName");
        configure?.Invoke(storeOptions);

        var store = options.UseStore(_ => new SqlServerSagaStateStore(storeOptions));
        return ensureCreated ? store.EnsureCreated() : store;
    }
}
