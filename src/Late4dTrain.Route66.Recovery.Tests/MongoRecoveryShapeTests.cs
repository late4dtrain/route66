using AutoFixture.Xunit2;
using Late4dTrain.Route66.Recovery.MongoDb;
using MongoDB.Bson;
using MongoDB.Driver;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Recovery.Tests;

public class MongoRecoveryShapeTests
{
    [SkippableTheory]
    [Trait("Category", "Integration")]
    [InlineAutoData("ROUTE66_MONGODB_CONNECTION_STRING")]
    public async Task ArrayFieldsCannotBlockScansOrAllowClaimsOrPurges(string variable, Guid id)
    {
        var settings = Environment.GetEnvironmentVariable(variable);
        Skip.If(string.IsNullOrWhiteSpace(settings), "Configure a disposable MongoDB recovery store.");
        using var client = new MongoClient(settings!);
        var database = client.GetDatabase("route66_tests");
        var collection = $"recovery_shape_{id:N}";
        try
        {
            var scenario = new Scenario(database, collection);
            this.Given(_ => scenario.GivenArrayFieldsBeforeValidDeliveries())
                .When(_ => scenario.WhenScanningSmallPages())
                .Then(_ => scenario.ThenOnlyTheValidDeliveryCanBeClaimed())
                .And(_ => scenario.AndOnlyTheValidCompletionCanBePurged())
                .BDDfy();
        }
        finally
        {
            await database.DropCollectionAsync(collection);
        }
    }

    private sealed class Scenario(IMongoDatabase database, string collection)
    {
        private const string Owner = "consumer";
        private const long Now = 100;
        private readonly IRecoveryStore _store = new MongoDbRecoveryStore(database, collection);
        private readonly IMongoCollection<BsonDocument> _rows = database.GetCollection<BsonDocument>(collection);

        public async Task GivenArrayFieldsBeforeValidDeliveries()
        {
            await _store.InitializeAsync(default);
            foreach (var status in new[] { RecoveryStatus.Pending, RecoveryStatus.Completed })
            {
                foreach (var field in new[] { "status", "document", "valid" })
                {
                    var key = $"{field}-{status}";
                    var row = new RecoveryRow(Owner, key, "original", status, Now, "{}");
                    (await _store.TryWriteAsync(row, null, null, default)).ShouldBeTrue();
                    if (field == "valid") continue;

                    // A scalar predicate also matches an element of a BSON array.
                    var array = field == "status" ? new BsonArray { (int)status } : new BsonArray { "{}" };
                    var result = await _rows.UpdateOneAsync(Builders<BsonDocument>.Filter.Eq("key", key),
                        Builders<BsonDocument>.Update.Set(field, array));
                    result.ModifiedCount.ShouldBe(1);
                }
                // A damaged index must not let the binary ID identify a different consumer's record.
                foreach (var field in new[] { "owner", "key" })
                {
                    var key = $"{field}-{status}";
                    var row = new RecoveryRow(Owner, key, "original", status, Now, "{}");
                    (await _store.TryWriteAsync(row, null, null, default)).ShouldBeTrue();
                    var result = await _rows.UpdateOneAsync(Builders<BsonDocument>.Filter.Eq("key", key),
                        Builders<BsonDocument>.Update.Set(field, "another-" + key));
                    result.ModifiedCount.ShouldBe(1);
                    await Assert.ThrowsAsync<InvalidOperationException>(() => _store.FindAsync(Owner, key, default));
                }
            }
        }

        public async Task WhenScanningSmallPages()
        {
            var work = await ((IRecoveryWorkQuery)_store).ReadWorkAsync(Owner, Now, default);
            work.Sum(group => group.Count).ShouldBe(2);
            work.Single(group => group.Status == RecoveryStatus.Pending).Count.ShouldBe(1);
            work.Single(group => group.Status == RecoveryStatus.Completed).Count.ShouldBe(1);
            var all = await _store.ScanAsync(Owner, RecoveryScan.All, Now, null, 2, default);
            all.Select(row => row.Key).ShouldBe(new[] { "valid-Completed", "valid-Pending" });
            var due = await _store.ScanAsync(Owner, RecoveryScan.Due, Now, null, 1, default);
            due.ShouldHaveSingleItem().Key.ShouldBe("valid-Pending");
            var expired = await _store.ScanAsync(Owner, RecoveryScan.Expired, Now, null, 1, default);
            expired.ShouldHaveSingleItem().Key.ShouldBe("valid-Completed");
        }

        public async Task ThenOnlyTheValidDeliveryCanBeClaimed()
        {
            Task<bool> Claim(string key) => _store.TryWriteAsync(
                new RecoveryRow(Owner, key, "claimed", RecoveryStatus.Leased, Now + 1, "{}"), "original", null, default);
            (await Claim("status-Pending")).ShouldBeFalse();
            (await Claim("document-Pending")).ShouldBeFalse();
            (await Claim("owner-Pending")).ShouldBeFalse();
            (await Claim("key-Pending")).ShouldBeFalse();
            (await Claim("valid-Pending")).ShouldBeTrue();
        }

        public async Task AndOnlyTheValidCompletionCanBePurged()
        {
            Task<bool> Purge(string key) => _store.TryPurgeAsync(Owner, key, "original", Now, default);
            (await Purge("status-Completed")).ShouldBeFalse();
            (await Purge("document-Completed")).ShouldBeFalse();
            (await Purge("owner-Completed")).ShouldBeFalse();
            (await Purge("key-Completed")).ShouldBeFalse();
            (await Purge("valid-Completed")).ShouldBeTrue();
        }
    }
}
