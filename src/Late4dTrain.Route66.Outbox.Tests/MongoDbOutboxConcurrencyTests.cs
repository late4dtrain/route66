using System.Reflection;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Outbox.MongoDb;
using MongoDB.Bson;
using MongoDB.Driver;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Outbox.Tests;

[Trait("Category", "Integration")]
public class MongoDbOutboxConcurrencyTests
{
    [SkippableTheory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public Task AConflictRequiresMajorityVisibilityOrCancellation(bool cancel, ReservationFixture fixture) =>
        RunAsync(fixture, () =>
        {
            this.Given(_ => fixture.GivenACommitWithDelayedMajorityVisibility(cancel))
                .When(_ => fixture.WhenAnotherReplicaReservesTheSameId())
                .Then(_ => fixture.ThenTheCommitWasConfirmedOrTheWaitWasCancelled(cancel))
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task AReceiptPurgedDuringVerificationCanBeReservedAgain(ReservationFixture fixture) =>
        RunAsync(fixture, () =>
        {
            this.Given(_ => fixture.GivenAReceiptThatExpiresDuringVerification())
                .When(_ => fixture.WhenTheReplicaCommitsAReplacement())
                .Then(_ => fixture.ThenTheReplacementIsStillCommitted())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task ConcurrentCleanupCannotEraseAReplacementDelivery(ReservationFixture fixture) =>
        RunAsync(fixture, () =>
        {
            this.Given(_ => fixture.GivenAnExpiringReceipt())
                .When(_ => fixture.WhenAReplacementCommitsBeforeThePurgeDeletesItsCandidates())
                .Then(_ => fixture.ThenTheReplacementIsStillCommitted())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task AConflictWithAnUnrelatedIndexIsNeverRetried(ReservationFixture fixture) =>
        RunAsync(fixture, () =>
        {
            this.Given(_ => fixture.GivenAnAdditionalUniqueIndex())
                .When(_ => fixture.WhenAnotherDeliveryViolatesThatIndex())
                .Then(_ => fixture.ThenTheDuplicateKeyErrorIsReportedImmediately())
                .BDDfy();
        });

    private static Task RunAsync(ReservationFixture fixture, Action scenario)
    {
        var connection = Environment.GetEnvironmentVariable("ROUTE66_OUTBOX_MONGODB_CONNECTION_STRING");
        Skip.If(string.IsNullOrWhiteSpace(connection), "Set ROUTE66_OUTBOX_MONGODB_CONNECTION_STRING for replica-set tests.");
        return Task.Run(async () =>
        {
            using var client = new MongoClient(connection);
            var name = "route66_concurrency_" + Guid.NewGuid().ToString("N");
            try
            {
                using (fixture)
                {
                    await fixture.InitializeAsync(client.GetDatabase(name));
                    scenario();
                }
            }
            finally
            {
                await client.DropDatabaseAsync(name);
            }
        });
    }

    public sealed class ReservationFixture : IDisposable
    {
        private const string Collection = "receipts";
        private readonly CancellationTokenSource _timeout = new();
        private readonly List<ReadConcern> _reads = new();
        private IMongoDatabase _database = null!;
        private MongoDbOutboxStore _store = null!;
        private MongoDbOutboxStore _replica = null!;
        private Exception? _failure;
        private int _inserts;

        public async Task InitializeAsync(IMongoDatabase database)
        {
            _timeout.CancelAfter(TimeSpan.FromSeconds(15));
            _database = database;
            _store = new MongoDbOutboxStore(database, Collection);
            await _store.InitializeAsync(_timeout.Token);
        }

        private async Task CommitAsync()
        {
            await using var reservation = await _store.BeginAsync("owner", "same", _timeout.Token);
            await reservation.ShouldNotBeNull().CommitAsync(null, null, [], _timeout.Token);
        }

        public async Task GivenACommitWithDelayedMajorityVisibility(bool cancel)
        {
            await CommitAsync();
            // The real server rejects the duplicate insert. Hide its first majority read on a single-node replica.
            _replica = new MongoDbOutboxStore(Interception.Wrap(_database, (method, concern, arguments) =>
            {
                if (method != "FindAsync")
                {
                    return;
                }

                _reads.Add(concern);
                if (_reads.Count == 1)
                {
                    arguments[0] = Builders<BsonDocument>.Filter.Eq("_id", "absent");
                }

                if (cancel && concern.Equals(ReadConcern.Local))
                {
                    _timeout.Cancel();
                }
            }), Collection);
        }

        public async Task WhenAnotherReplicaReservesTheSameId()
        {
            _failure = await Record.ExceptionAsync(async () =>
            {
                await using var winner = await _replica.BeginAsync("owner", "same", _timeout.Token);
                winner.ShouldBeNull();
            });
        }

        public void ThenTheCommitWasConfirmedOrTheWaitWasCancelled(bool cancel)
        {
            if (cancel)
            {
                _reads.ShouldBe(new[] { ReadConcern.Majority, ReadConcern.Local });
                _failure.ShouldBeAssignableTo<OperationCanceledException>();
            }
            else
            {
                _failure.ShouldBeNull();
                _reads.ShouldBe(new[] { ReadConcern.Majority, ReadConcern.Local, ReadConcern.Majority });
            }
        }

        public async Task GivenAReceiptThatExpiresDuringVerification()
        {
            await CommitAsync();
            _replica = new MongoDbOutboxStore(Interception.Wrap(_database, (method, concern, _) =>
            {
                if (method == "FindAsync" && concern.Equals(ReadConcern.Majority))
                {
                    _store.PurgeAsync("owner", TimeSpan.Zero, 1, _timeout.Token).GetAwaiter().GetResult().ShouldBe(1);
                }
            }), Collection);
        }

        public async Task WhenTheReplicaCommitsAReplacement()
        {
            await using var replacement = await _replica.BeginAsync("owner", "same", _timeout.Token);
            await replacement.ShouldNotBeNull().CommitAsync(null, null, [], _timeout.Token);
        }

        public async Task GivenAnExpiringReceipt()
        {
            await CommitAsync();
            _replica = new MongoDbOutboxStore(Interception.Wrap(_database, (method, _, _) =>
            {
                if (method == "DeleteManyAsync")
                {
                    _store.PurgeAsync("owner", TimeSpan.Zero, 1, _timeout.Token).GetAwaiter().GetResult().ShouldBe(1);
                    CommitAsync().GetAwaiter().GetResult();
                }
            }), Collection);
        }

        public async Task WhenAReplacementCommitsBeforeThePurgeDeletesItsCandidates() =>
            (await _replica.PurgeAsync("owner", TimeSpan.Zero, 1, _timeout.Token)).ShouldBe(0);

        public async Task ThenTheReplacementIsStillCommitted()
        {
            (await _store.IsCommittedAsync("owner", "same", _timeout.Token)).ShouldBeTrue();
        }

        public async Task GivenAnAdditionalUniqueIndex()
        {
            await _database.GetCollection<BsonDocument>(Collection).Indexes.CreateOneAsync(
                new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("_id.owner"),
                    new CreateIndexOptions { Unique = true }), cancellationToken: _timeout.Token);
            await CommitAsync();
            _replica = new MongoDbOutboxStore(Interception.Wrap(_database, (method, _, _) =>
            {
                if (method == "InsertOneAsync")
                {
                    _inserts++;
                }
            }), Collection);
        }

        public async Task WhenAnotherDeliveryViolatesThatIndex() =>
            _failure = await Record.ExceptionAsync(() => _replica.BeginAsync("owner", "other", _timeout.Token));

        public void ThenTheDuplicateKeyErrorIsReportedImmediately()
        {
            _failure.ShouldBeOfType<MongoWriteException>().WriteError.Category.ShouldBe(ServerErrorCategory.DuplicateKey);
            _inserts.ShouldBe(1);
        }

        public void Dispose() => _timeout.Dispose();
    }

    // Control the race at the driver boundary, without sleeps, server failpoints or admin privileges.
    public class Interception : DispatchProxy
    {
        private object _target = null!;
        private Action<string, ReadConcern, object?[]> _before = null!;

        public static T Wrap<T>(T target, Action<string, ReadConcern, object?[]> before) where T : class
        {
            var proxy = Create<T, Interception>();
            var interceptor = (Interception)(object)proxy;
            interceptor._target = target;
            interceptor._before = before;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (_target is IMongoCollection<BsonDocument> collection)
            {
                _before(targetMethod!.Name, collection.Settings.ReadConcern, args!);
            }

            var result = targetMethod!.Invoke(_target, args);
            return result is IMongoCollection<BsonDocument> next ? Wrap(next, _before) : result;
        }
    }
}
