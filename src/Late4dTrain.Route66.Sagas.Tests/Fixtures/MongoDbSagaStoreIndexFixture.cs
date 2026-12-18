using Late4dTrain.Route66.Sagas.MongoDb;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Shouldly;

namespace Late4dTrain.Route66.Sagas.Tests.Fixtures;

public class MongoDbSagaStoreIndexFixture : IDisposable
{
    private const string SagaName = "Late4dTrain.Checkout";
    private const string Batch = """[{"InputReceipt":"order","Kind":"event"}]""";
    private const string History = """{"InstanceId":"checkout","Owner":"urn:shop","MessageIds":["order"]}""";
    private readonly string _collectionName = DurableStores.FreshName("indexed");
    private readonly DateTimeOffset _cutOff = DateTimeOffset.UtcNow.AddMinutes(1);
    private MongoClient? _client;
    private MongoDbSagaStateStore? _store;
    private IReadOnlyList<string>? _keys;
    private IMongoDatabase? _database;
    private BsonDocument? _plan;
    private BsonDocument? _query;

    private const string DatabaseName = "route66_tests";

    // Without a database, only the rendered filters can be compared.
    public void SkipUnlessMongoDbIsAvailable()
    {
        Skip.If(Unavailable is not null, Unavailable);
    }

    public async Task GivenACollectionTheStoreHasCreated()
    {
        var connectionString = DurableStores.ConnectionString(DurableStores.MongoDbVariable)!;
        var options = new MongoDbSagaStoreOptions { DatabaseName = DatabaseName, CollectionName = _collectionName };

        _client = new MongoClient(connectionString);
        _database = _client.GetDatabase(DatabaseName);
        _store = new MongoDbSagaStateStore(options, _database);
        await _store.EnsureCreatedAsync();
        await _store.InsertAsync(SagaName, "pending", new SagaRecord("""{"Step":1}""", Batch, History));
        await _store.InsertAsync(SagaName, "idle", new SagaRecord("""{"Step":1}""", null, History));
    }

    public async Task AndAnArrayContainingThePendingJson()
    {
        await _store!.InsertAsync(SagaName, "malformed", new SagaRecord(null, Batch, History));
        await _database!.GetCollection<BsonDocument>(_collectionName).UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id.sagaKey", "malformed"),
            Builders<BsonDocument>.Update.Set("unsentMessages", new BsonArray { Batch }));
    }

    public async Task AndMalformedAndAliasedIdentities()
    {
        var collection = _database!.GetCollection<BsonDocument>(_collectionName);
        var stored = await collection.Find(Builders<BsonDocument>.Filter.Eq("_id.sagaKey", "pending")).SingleAsync();
        var invalid = new List<BsonDocument>
        {
            new() { { "sagaName", SagaName } },
            new() { { "sagaName", SagaName }, { "sagaKey", new BsonArray { "a" } } },
            new() { { "sagaName", new BsonArray { SagaName } }, { "sagaKey", "b" } },
            new() { { "sagaKey", "pending" }, { "sagaName", SagaName } },
            new() { { "sagaName", SagaName }, { "sagaKey", "pending" }, { "extra", 1 } }
        };
        for (var i = 0; i < 20; i++)
            invalid.Add(new BsonDocument { { "sagaName", SagaName }, { "sagaKey", i } });
        await collection.InsertManyAsync(invalid.Select(id =>
        {
            var malformed = stored.DeepClone().AsBsonDocument;
            malformed["_id"] = id;
            return malformed;
        }));
    }

    public async Task AndOnlyCanonicalKeysCanOccupyAPhysicalPage()
    {
        var query = (ISagaPageQuery)_store!;
        foreach (var kind in new[] { SagaPageKind.Pending, SagaPageKind.Timers })
        {
            var page = await query.ReadPageAsync(SagaName, kind, _cutOff, null, null, 1);
            page.Items.ShouldHaveSingleItem().Key.ShouldBe("pending");
            (await query.ReadPageAsync(SagaName, kind, _cutOff, "pending", null, 1)).Items.ShouldBeEmpty();
        }
        (await query.ReadPageAsync(SagaName, SagaPageKind.Pending, _cutOff, null, null, 100))
            .Items.ShouldHaveSingleItem().Key.ShouldBe("pending");
    }

    public async Task AndMalformedVersionsAndPayloadFields()
    {
        var collection = _database!.GetCollection<BsonDocument>(_collectionName);
        var stored = await collection.Find(Builders<BsonDocument>.Filter.Eq("_id.sagaKey", "pending")).SingleAsync();
        foreach (var field in new[] { "version", "state", "handledMessageIds", "maintenanceTicks" })
        {
            var damaged = stored.DeepClone().AsBsonDocument;
            damaged["_id"]["sagaKey"] = "bad-" + field;
            damaged[field] = field == "maintenanceTicks" ? new BsonInt64(-1) : new BsonArray { stored[field] };
            await collection.InsertOneAsync(damaged);
        }
    }

    public async Task WhenFindingPendingDeliveries()
    {
        _keys = await ((ISagaPendingDeliveryQuery)_store!).FindPendingKeysAsync(SagaName, "order");
    }

    public void ThenOnlyTheStringBatchShouldMatch() => _keys!.ShouldBe(new[] { "pending" });

    public async Task AndOnlyTheStringBatchCanOccupyAResenderPage()
    {
        var candidates = await _store!.FindWithUnsentMessagesAsync(_cutOff, 100);
        candidates.ShouldHaveSingleItem().SagaKey.ShouldBe("pending");
    }

    public void Dispose()
    {
        if (_client is null)
        {
            return;
        }

        try
        {
            _store?.Dispose();
            _database?.DropCollection(_collectionName);
        }
        finally
        {
            _client.Dispose();
            _client = null;
        }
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
        query[condition.Name]["$type"].ShouldBe(condition.Value["$type"]);
        query[condition.Name]["$not"]["$type"].AsInt32.ShouldBe((int)BsonType.Array);
    }

    private static string? Unavailable => DurableStores.Unavailable(DurableStores.MongoDbVariable, "MongoDB");

    private static BsonDocument Render(FilterDefinition<BsonDocument> filter)
    {
        return filter.Render(new RenderArgs<BsonDocument>(BsonSerializer.LookupSerializer<BsonDocument>(), BsonSerializer.SerializerRegistry));
    }
}
