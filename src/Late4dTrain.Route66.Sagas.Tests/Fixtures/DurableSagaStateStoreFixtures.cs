using Late4dTrain.Route66.Sagas.AzureTableStorage;
using Late4dTrain.Route66.Sagas.MongoDb;
using Late4dTrain.Route66.Sagas.PostgreSql;
using Late4dTrain.Route66.Sagas.SqlServer;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace Late4dTrain.Route66.Sagas.Tests.Fixtures;

// Each durable store runs the contract against a real database, named by an environment variable; without it, its tests
// are skipped. The table or collection is created once per test run.
public class SqlServerSagaStateStoreFixture : SagaStateStoreContractFixture
{
    public const string ConnectionStringVariable = "ROUTE66_SQLSERVER_CONNECTION_STRING";

    private static readonly Lazy<SqlServerSagaStoreOptions> Options = new(() =>
    {
        var options = new SqlServerSagaStoreOptions { ConnectionString = ConnectionString! };
        using var connection = new SqlConnection(options.ConnectionString);
        connection.Open();
        using var command = new SqlCommand(SqlServerSagaStateStore.GetCreateTableScript(options), connection);
        command.ExecuteNonQuery();

        return options;
    });

    private static string? ConnectionString => Environment.GetEnvironmentVariable(ConnectionStringVariable);

    protected override string? Unavailable => ConnectionString is null ? $"Set {ConnectionStringVariable} to test the SQL Server store." : null;

    protected override ISagaStateStore CreateStore()
    {
        return new SqlServerSagaStateStore(Options.Value);
    }
}

public class PostgreSqlSagaStateStoreFixture : SagaStateStoreContractFixture
{
    public const string ConnectionStringVariable = "ROUTE66_POSTGRESQL_CONNECTION_STRING";

    private static readonly Lazy<PostgreSqlSagaStoreOptions> Options = new(() =>
    {
        var options = new PostgreSqlSagaStoreOptions { ConnectionString = ConnectionString! };
        using var connection = new NpgsqlConnection(options.ConnectionString);
        connection.Open();
        using var command = new NpgsqlCommand(PostgreSqlSagaStateStore.GetCreateTableScript(options), connection);
        command.ExecuteNonQuery();

        return options;
    });

    private static string? ConnectionString => Environment.GetEnvironmentVariable(ConnectionStringVariable);

    protected override string? Unavailable => ConnectionString is null ? $"Set {ConnectionStringVariable} to test the PostgreSQL store." : null;

    protected override ISagaStateStore CreateStore()
    {
        return new PostgreSqlSagaStateStore(Options.Value);
    }
}

public class MongoDbSagaStateStoreFixture : SagaStateStoreContractFixture
{
    public const string ConnectionStringVariable = "ROUTE66_MONGODB_CONNECTION_STRING";

    private static string? ConnectionString => Environment.GetEnvironmentVariable(ConnectionStringVariable);

    protected override string? Unavailable => ConnectionString is null ? $"Set {ConnectionStringVariable} to test the MongoDB store." : null;

    protected override ISagaStateStore CreateStore()
    {
        return new MongoDbSagaStateStore(new MongoDbSagaStoreOptions { ConnectionString = ConnectionString!, DatabaseName = "route66_tests" });
    }
}

public class AzureTableSagaStateStoreFixture : SagaStateStoreContractFixture
{
    public const string ConnectionStringVariable = "ROUTE66_AZURE_TABLES_CONNECTION_STRING";

    private static readonly Lazy<AzureTableSagaStoreOptions> Options = new(() =>
    {
        var options = new AzureTableSagaStoreOptions { ConnectionString = ConnectionString!, TableName = "Route66SagasTests" };
        new AzureTableSagaStateStore(options).CreateTableIfNotExistsAsync().GetAwaiter().GetResult();

        return options;
    });

    private static string? ConnectionString => Environment.GetEnvironmentVariable(ConnectionStringVariable);

    protected override string? Unavailable => ConnectionString is null ? $"Set {ConnectionStringVariable} to test the Azure Table Storage store." : null;

    protected override ISagaStateStore CreateStore()
    {
        return new AzureTableSagaStateStore(Options.Value);
    }
}
