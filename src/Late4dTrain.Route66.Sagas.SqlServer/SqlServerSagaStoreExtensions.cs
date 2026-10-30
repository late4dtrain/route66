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
}
