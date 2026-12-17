using Late4dTrain.Route66.Sagas.AzureTableStorage;
using Late4dTrain.Route66.Sagas.MongoDb;
using Late4dTrain.Route66.Sagas.PostgreSql;
using Late4dTrain.Route66.Sagas.SqlServer;
using Shouldly;

namespace Late4dTrain.Route66.Sagas.Tests.Fixtures;

public abstract class SagaStoreSchemaFixture
{
    private const string SagaName = "Late4dTrain.Checkout";

    private readonly string _sagaKey = Guid.NewGuid().ToString();
    private ISagaStateStore? _store;

    // A store pointed at a schema, table, database or collection nothing has created yet.
    protected abstract ISagaStateStore CreateStoreWhereNothingExistsYet();

    protected virtual Task ValidateKeysAsync(ISagaStateStore store) => Task.CompletedTask;

    protected virtual string? Unavailable => null;

    public void SkipUnlessTheStoreIsAvailable()
    {
        Skip.If(Unavailable is not null, Unavailable);
    }

    public void GivenAStoreWhoseTableOrCollectionDoesNotExistYet()
    {
        _store = CreateStoreWhereNothingExistsYet();
    }

    public void WhenEnsuringItIsCreated()
    {
        ((ISagaStoreSchema)_store!).EnsureCreatedAsync().GetAwaiter().GetResult();
    }

    public void AndEnsuringItIsCreatedAgain()
    {
        WhenEnsuringItIsCreated();
    }

    public void AndASagaIsStored()
    {
        const string pending = """[{"InputReceipt":"order","Kind":"event"}]""";
        const string history = """{"InstanceId":"checkout","Owner":"urn:shop","MessageIds":["order"]}""";
        _store!.InsertAsync(SagaName, _sagaKey, new SagaRecord("""{"Step":1}""", pending, history)).GetAwaiter().GetResult();
    }

    public void ThenSagasCanBeStoredFoundAndLookedUpForUnsentMessages()
    {
        ValidateKeysAsync(_store!).GetAwaiter().GetResult();
        AndASagaIsStored();

        _store!.FindAsync(SagaName, _sagaKey).GetAwaiter().GetResult().ShouldNotBeNull();
        _store.FindWithUnsentMessagesAsync(DateTimeOffset.UtcNow.AddMinutes(1), 10).GetAwaiter().GetResult()
            .ShouldContain(saga => saga.SagaKey == _sagaKey);
    }

    public void ThenTheSagaShouldStillBeThere()
    {
        var saved = _store!.FindAsync(SagaName, _sagaKey).GetAwaiter().GetResult().ShouldNotBeNull();
        SagaHistory.Read(saved).BelongsTo(new SagaSettings(100, "urn:shop", [SagaName]), SagaName).ShouldBeTrue();
        PendingDeliveryFilter.MayMatch(saved.UnsentMessages, "order").ShouldBeTrue();
    }
}

public class InMemorySagaStoreSchemaFixture : SagaStoreSchemaFixture
{
    protected override ISagaStateStore CreateStoreWhereNothingExistsYet() => new InMemorySagaStateStore();
}

// A fresh schema as well as a fresh table, to show EnsureCreated creates the schema too.
public class SqlServerSagaStoreSchemaFixture : SagaStoreSchemaFixture
{
    protected override Task ValidateKeysAsync(ISagaStateStore store) => ((SqlServerSagaStateStore)store).ValidateSchemaAsync();

    protected override string? Unavailable => DurableStores.Unavailable(DurableStores.SqlServerVariable, "SQL Server");

    protected override ISagaStateStore CreateStoreWhereNothingExistsYet() => new SqlServerSagaStateStore(new SqlServerSagaStoreOptions
    {
        ConnectionString = DurableStores.ConnectionString(DurableStores.SqlServerVariable)!,
        Schema = DurableStores.FreshName("route66"),
        TableName = DurableStores.FreshName("Sagas")
    });
}

public class PostgreSqlSagaStoreSchemaFixture : SagaStoreSchemaFixture
{
    protected override Task ValidateKeysAsync(ISagaStateStore store) => ((PostgreSqlSagaStateStore)store).ValidateKeyComparisonAsync();

    protected override string? Unavailable => DurableStores.Unavailable(DurableStores.PostgreSqlVariable, "PostgreSQL");

    protected override ISagaStateStore CreateStoreWhereNothingExistsYet() => new PostgreSqlSagaStateStore(new PostgreSqlSagaStoreOptions
    {
        ConnectionString = DurableStores.ConnectionString(DurableStores.PostgreSqlVariable)!,
        Schema = DurableStores.FreshName("route66"),
        TableName = DurableStores.FreshName("sagas")
    });
}

public class MongoDbSagaStoreSchemaFixture : SagaStoreSchemaFixture
{
    protected override Task ValidateKeysAsync(ISagaStateStore store) => ((MongoDbSagaStateStore)store).ValidateKeyComparisonAsync();

    protected override string? Unavailable => DurableStores.Unavailable(DurableStores.MongoDbVariable, "MongoDB");

    protected override ISagaStateStore CreateStoreWhereNothingExistsYet() => new MongoDbSagaStateStore(new MongoDbSagaStoreOptions
    {
        ConnectionString = DurableStores.ConnectionString(DurableStores.MongoDbVariable)!,
        DatabaseName = DurableStores.FreshName("route66"),
        CollectionName = "sagas"
    });
}

public class AzureTableSagaStoreSchemaFixture : SagaStoreSchemaFixture
{
    protected override string? Unavailable => DurableStores.Unavailable(DurableStores.AzureTablesVariable, "Azure Table Storage");

    protected override ISagaStateStore CreateStoreWhereNothingExistsYet() => new AzureTableSagaStateStore(new AzureTableSagaStoreOptions
    {
        ConnectionString = DurableStores.ConnectionString(DurableStores.AzureTablesVariable)!,
        TableName = DurableStores.FreshName("Sagas")
    });
}
