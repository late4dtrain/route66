using Late4dTrain.Route66.Sagas.MongoDb;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Shouldly;

namespace Late4dTrain.Route66.Sagas.Tests.Fixtures;

public class MongoDbSagaStoreIndexFixture
{
    private readonly string _collectionName = DurableStores.FreshName("indexed");
    private readonly DateTimeOffset _cutOff = DateTimeOffset.UtcNow.AddMinutes(1);
    private IMongoDatabase? _database;
    private BsonDocument? _plan;
    private BsonDocument? _query;

    private const string DatabaseName = "route66_tests";

    // Without a database, only the rendered filters can be compared.
    public void SkipUnlessMongoDbIsAvailable()
    {
        Skip.If(Unavailable is not null, Unavailable);
    }

    public void GivenACollectionTheStoreHasCreated()
    {
        var connectionString = DurableStores.ConnectionString(DurableStores.MongoDbVariable)!;
        var options = new MongoDbSagaStoreOptions { ConnectionString = connectionString, DatabaseName = DatabaseName, CollectionName = _collectionName };

        using var store = new MongoDbSagaStateStore(options);
        store.EnsureCreatedAsync().GetAwaiter().GetResult();
        store.InsertAsync("Late4dTrain.Checkout", Guid.NewGuid().ToString(), new SagaRecord("""{"Step":1}""", """[{"Kind":"event"}]""", null)).GetAwaiter().GetResult();
        store.InsertAsync("Late4dTrain.Checkout", Guid.NewGuid().ToString(), new SagaRecord("""{"Step":1}""", null, null)).GetAwaiter().GetResult();

        _database = new MongoClient(connectionString).GetDatabase(DatabaseName);
    }

    public void WhenMongoDbPlansTheResendersQuery()
    {
        var filter = Render(MongoDbSagaStateStore.UnsentChangedBefore(_cutOff));
        var explain = new BsonDocument
        {
            ["explain"] = new BsonDocument { ["find"] = _collectionName, ["filter"] = filter },
            ["verbosity"] = "queryPlanner"
        };

        _plan = _database!.RunCommand<BsonDocument>(explain)["queryPlanner"]["winningPlan"].AsBsonDocument;
    }

    public void ThenItShouldReadTheUnsentIndexAndNotScanTheCollection()
    {
        var plan = _plan!.ToJson();

        plan.ShouldContain("IXSCAN", Case.Sensitive);
        plan.ShouldContain("\"indexName\" : \"unsent\"", Case.Sensitive);
        plan.ShouldNotContain("COLLSCAN", Case.Sensitive);
    }

    public void GivenTheResendersQuery()
    {
        _query = Render(MongoDbSagaStateStore.UnsentChangedBefore(_cutOff));
    }

    public void ThenTheResendersQueryShouldIncludeTheIndexsCondition()
    {
        var query = _query!;

        var condition = Render(MongoDbSagaStateStore.HasUnsentMessages).Elements.Single();

        query.Contains(condition.Name).ShouldBeTrue();
        query[condition.Name].ShouldBe(condition.Value);
    }

    private static string? Unavailable => DurableStores.Unavailable(DurableStores.MongoDbVariable, "MongoDB");

    private static BsonDocument Render(FilterDefinition<BsonDocument> filter)
    {
        return filter.Render(new RenderArgs<BsonDocument>(BsonSerializer.LookupSerializer<BsonDocument>(), BsonSerializer.SerializerRegistry));
    }
}
