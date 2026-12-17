using Late4dTrain.Route66.Sagas.AzureTableStorage;
using Late4dTrain.Route66.Sagas.MongoDb;
using Late4dTrain.Route66.Sagas.PostgreSql;
using Late4dTrain.Route66.Sagas.SqlServer;

namespace Late4dTrain.Route66.Sagas.Tests.Fixtures;

// Each durable store runs the contract against a real database, named by an environment variable; without it, its tests
// are skipped. The store creates its own table or collection, once per test run, through EnsureCreatedAsync.
public static class DurableStores
{
    public const string SqlServerVariable = "ROUTE66_SQLSERVER_CONNECTION_STRING";
    public const string PostgreSqlVariable = "ROUTE66_POSTGRESQL_CONNECTION_STRING";
    public const string MongoDbVariable = "ROUTE66_MONGODB_CONNECTION_STRING";
    public const string AzureTablesVariable = "ROUTE66_AZURE_TABLES_CONNECTION_STRING";

    public static string? ConnectionString(string variable) => Environment.GetEnvironmentVariable(variable);

    public static string? Unavailable(string variable, string store) =>
        ConnectionString(variable) is null ? $"Set {variable} to test the {store} store." : null;

    // Letters and digits only, so the name suits every store, including Azure table names.
    public static string FreshName(string prefix) => prefix + Guid.NewGuid().ToString("N")[..12];

    public static TStore Created<TStore>(TStore store) where TStore : ISagaStoreSchema
    {
        store.EnsureCreatedAsync().GetAwaiter().GetResult();
        return store;
    }
}

public class SqlServerSagaStateStoreFixture : SagaStateStoreContractFixture
{
    private static readonly Lazy<SqlServerSagaStateStore> Store = new(() =>
        DurableStores.Created(new SqlServerSagaStateStore(new SqlServerSagaStoreOptions { ConnectionString = DurableStores.ConnectionString(DurableStores.SqlServerVariable)! })));

    protected override string? Unavailable => DurableStores.Unavailable(DurableStores.SqlServerVariable, "SQL Server");

    protected override ISagaStateStore CreateStore() => Store.Value;

    private static readonly Lazy<SqlServerSagaStateStore> Exact = new(() =>
        DurableStores.Created(new SqlServerSagaStateStore(new SqlServerSagaStoreOptions
        {
            ConnectionString = DurableStores.ConnectionString(DurableStores.SqlServerVariable)!,
            TableName = DurableStores.FreshName("ExactSagas"),
            UseExactKeys = true
        })));

    protected override ISagaStateStore CreateExactStore() => Exact.Value;
}

public class PostgreSqlSagaStateStoreFixture : SagaStateStoreContractFixture
{
    private static readonly Lazy<PostgreSqlSagaStateStore> Store = new(() =>
        DurableStores.Created(new PostgreSqlSagaStateStore(new PostgreSqlSagaStoreOptions { ConnectionString = DurableStores.ConnectionString(DurableStores.PostgreSqlVariable)! })));

    protected override string? Unavailable => DurableStores.Unavailable(DurableStores.PostgreSqlVariable, "PostgreSQL");

    protected override ISagaStateStore CreateStore() => Store.Value;
}

public class MongoDbSagaStateStoreFixture : SagaStateStoreContractFixture
{
    private static readonly Lazy<MongoDbSagaStateStore> Store = new(() =>
        DurableStores.Created(new MongoDbSagaStateStore(new MongoDbSagaStoreOptions { ConnectionString = DurableStores.ConnectionString(DurableStores.MongoDbVariable)!, DatabaseName = "route66_tests" })));

    protected override string? Unavailable => DurableStores.Unavailable(DurableStores.MongoDbVariable, "MongoDB");

    protected override ISagaStateStore CreateStore() => Store.Value;
}

public class AzureTableSagaStateStoreFixture : SagaStateStoreContractFixture
{
    private static readonly Lazy<AzureTableSagaStateStore> Store = new(() =>
        DurableStores.Created(new AzureTableSagaStateStore(new AzureTableSagaStoreOptions { ConnectionString = DurableStores.ConnectionString(DurableStores.AzureTablesVariable)!, TableName = "Route66SagasTests" })));

    protected override string? Unavailable => DurableStores.Unavailable(DurableStores.AzureTablesVariable, "Azure Table Storage");

    protected override ISagaStateStore CreateStore() => Store.Value;
}
