using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox.MongoDb;
using Late4dTrain.Route66.Outbox.Tests.Fixtures;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Outbox.Tests;

[Trait("Category", "Integration")]
public partial class MongoDbOutboxTests(MongoDbOutboxTests.ClientFixture fixture) : IClassFixture<MongoDbOutboxTests.ClientFixture>
{
    private const string Variable = "ROUTE66_OUTBOX_MONGODB_CONNECTION_STRING";
    private const string Collection = "outgoing";

    [SkippableTheory]
    [AutoData]
    public Task TwoReplicasReadTheSameDueWorkWithoutClaimingIt(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () => scenario.CreateWorkFixture().Run());

    [SkippableTheory]
    [AutoData]
    public Task SavedEventsUpgradeOnlyThroughRegisteredOutgoingMigrations(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () => scenario.CreateContractFixture().Run());

    [SkippableTheory]
    [AutoData]
    public Task QuarantineAndResumePreserveTheFailedCursorAndScheduledChild(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            var recovery = scenario.CreateRecoveryFixture();
            this.Given(_ => recovery.GivenAFailedBatchAndAnOverdueSchedule())
                .When(_ => recovery.WhenTheSecondWorkerSweeps())
                .Then(_ => recovery.ThenBothFailuresAreFencedAndProtectedFromCleanup())
                .And(_ => recovery.AndResumingTheChildDoesNotReleaseTheQuarantinedParent())
                .And(_ => recovery.AndOnlyTheFailedMessageAndItsTailRunAgain())
                .And(_ => recovery.AndStaleFailuresCannotRewriteANewerLeaseOrCheckpoint())
                .And(_ => recovery.AndCorruptRecoveryDataCannotHideOrReleaseOtherQuarantines())
                .BDDfy();
        });

    [SkippableTheory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public Task AnArrayOwnerCannotBeObservedClaimedOrPurgedAsAnIndividualOwner(bool pending, DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenAnArrayOwner(pending))
                .When(_ => scenario.WhenAWorkerLooksForAnIndividualOwner())
                .Then(_ => scenario.ThenNoWorkOrReceiptsBelongToThatOwner())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task InvalidRecoveryFieldsDoNotBlockHealthyClaimsOrQuarantinePages(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenInconsistentRecoveryDocuments())
                .When(_ => scenario.WhenReinitializingTheCollection())
                .Then(_ => scenario.ThenOnlyValidRecoveryDocumentsCanBeClaimedOrResumed())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task HandlerFailure_RollsBackTheOrderReceiptAndBatchBeforeRedelivery(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenAHandlerThatFailsBeforeCommit())
                .When(_ => scenario.WhenTheHandlerFailsAndTheOrderIsRedelivered())
                .Then(_ => scenario.ThenOnlyTheSuccessfulOrderAndItsMessagesAreCommitted())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task Restart_ResumesAtTheFailedMessageWithoutRehandlingOrReplayingThePrefix(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenAFailurePublishingTheSecondMessage())
                .When(_ => scenario.WhenARestartedDispatcherRetriesAndTheOrderIsRedelivered())
                .Then(_ => scenario.ThenOnlyTheFailedPublicationIsRepeated())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task ANewDeliveryWithADuplicateBusinessKey_IsNotMistakenForAHandledMessage(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenAnExistingOrder())
                .When(_ => scenario.WhenANewDeliveryReusesTheBusinessKey())
                .Then(_ => scenario.ThenTheDuplicateKeyErrorReachesTheCaller())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task AReclaimedLease_ResumesAtTheSavedPositionAndFencesThePreviousWorker(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenAPartiallySentBatchWithAnAbandonedLease())
                .When(_ => scenario.WhenAnotherWorkerReclaimsTheBatch())
                .Then(_ => scenario.ThenOnlyTheNewWorkerCanCompleteAndPurgeTheBatch())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task Purge_RespectsRetentionPageSizeAndApplicationOwnership(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenPendingAndCompletedBatchesFromTwoOwners())
                .When(_ => scenario.WhenPurgingWithRetentionAndPageLimits())
                .Then(_ => scenario.ThenOnlyThePendingBatchCanBeClaimed())
                .BDDfy();
        });

    public sealed partial class DatabaseFixture : IAsyncDisposable
    {
        private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
        private IMongoDatabase _database = null!;
        private ServiceProvider _provider = null!;
        private Orders _orders = null!;
        private Publication _failed = null!;
        private Exception? _error;
        private IOutboxStore _store = null!;
        private IOutboxStore _other = null!;
        private IOutboxReceiptLookup _lookup = null!;
        private OutboxBatch _abandoned = null!;
        private OutboxBatch _current = null!;
        private readonly List<int> _purged = new();

        private OutboxDispatcher Dispatcher => _provider.GetRequiredService<OutboxDispatcher>();

        public void UseDatabase(IMongoDatabase database) => _database = database;

        private readonly Guid _revision = Guid.NewGuid();

        private Diagnostics.WorkSample _snapshot = null!;
        private OutboxBatch? _claimed;

        public async Task GivenAnArrayOwner(bool pending)
        {
            _store = NewStore(_database);
            await _store.InitializeAsync(default);
            var collection = _database.GetCollection<BsonDocument>(Collection);
            var row = new BsonDocument
            {
                ["_id"] = new BsonDocument { ["owner"] = new BsonArray { "orders", "billing" }, ["id"] = "foreign" },
                ["reservationId"] = Guid.NewGuid().ToString("N"),
                ["outstanding"] = pending ? 1 : 0,
                ["nextIndex"] = 0
            };
            if (pending)
            {
                row["payload"] = "batch";
                row["availableAt"] = DateTime.UnixEpoch;
            }
            else row["completedAt"] = DateTime.UnixEpoch;
            await collection.InsertOneAsync(row);
        }

        public async Task WhenAWorkerLooksForAnIndividualOwner()
        {
            _snapshot = await ((IOutboxWorkQuery)_store).ReadWorkAsync("orders", TimeSpan.Zero, default);
            _claimed = await _store.ClaimAsync("orders", null, Lease, default);
            _purged.Add(await _store.PurgeAsync("orders", TimeSpan.Zero, 1, default));
        }

        public void ThenNoWorkOrReceiptsBelongToThatOwner()
        {
            _snapshot.Due.ShouldBe(0);
            _snapshot.Expired.ShouldBe(0);
            _claimed.ShouldBeNull();
            _purged.ShouldHaveSingleItem().ShouldBe(0);
        }

        public async Task GivenInconsistentRecoveryDocuments()
        {
            _store = NewStore(_database);
            await _store.InitializeAsync(default);
            var collection = _database.GetCollection<BsonDocument>(Collection);
            var update = Builders<BsonDocument>.Update;
            foreach (var id in new[] { "deferred", "broken", "inconsistent", "valid", "ready", "stale" })
            {
                await CommitAsync(_store, "orders", id, "batch");
                var filter = Builders<BsonDocument>.Filter.Eq("_id.id", id);
                if (id is "deferred" or "broken")
                {
                    await collection.UpdateOneAsync(filter, update.Set("recoveryData", new BsonArray { "bad" }));
                }
                if (id is "broken" or "valid")
                {
                    await collection.UpdateOneAsync(filter, update.Set("quarantineRevision", _revision.ToString("N")).Unset("availableAt"));
                }
                if (id == "valid")
                {
                    await collection.UpdateOneAsync(filter, update.Set("recoveryData", "valid"));
                }
                if (id == "inconsistent")
                {
                    await collection.UpdateOneAsync(filter, update.Set("quarantineRevision", _revision.ToString("N")));
                }
                if (id == "stale")
                {
                    // A quarantine can contain contradictory old fields. Neither a worker nor cleanup may own it.
                    await collection.UpdateOneAsync(filter, update.Set("quarantineRevision", _revision.ToString("N")).Set("leaseId", "stale")
                        .Set("availableAt", DateTime.UtcNow.AddHours(1)).Set("completedAt", DateTime.UnixEpoch).Set("outstanding", 0));
                }
            }
        }

        public async Task ThenOnlyValidRecoveryDocumentsCanBeClaimedOrResumed()
        {
            var store = (IOutboxRecoveryStore)_store;
            var work = await ((IOutboxWorkQuery)store).ReadWorkAsync("orders", TimeSpan.Zero, default);
            work.Quarantined.ShouldBe(4);
            work.Due.ShouldBe(1);
            work.Leased.ShouldBe(0);
            work.Expired.ShouldBe(0);
            work.OldestExpired.ShouldBeNull();
            (await store.PurgeAsync("orders", TimeSpan.Zero, 10, default)).ShouldBe(0);
            (await store.ClaimAsync("orders", "deferred", Lease, default)).ShouldBeNull();
            (await store.ClaimAsync("orders", null, Lease, default)).ShouldNotBeNull().Id.ShouldBe("ready");
            (await store.ClaimAsync("orders", null, Lease, default)).ShouldBeNull();
            var page = await store.ListQuarantinedAsync("orders", null, 10, default);
            page.Select(row => row.Id).ShouldBe(new[] { "broken", "inconsistent", "stale", "valid" });
            page[0].RecoveryData.ShouldBeNull();
            page[1].RecoveryData.ShouldBeNull();
            page[2].RecoveryData.ShouldBeNull();
            page[3].RecoveryData.ShouldBe("valid");
            (await store.TryResumeAsync("orders", "broken", _revision, "replacement", default)).ShouldBeFalse();
        }

        public void GivenAHandlerThatFailsBeforeCommit()
        {
            _orders = new Orders(_database) { FailHandler = true };
            _provider = _orders.BuildProvider();
        }

        public async Task WhenTheHandlerFailsAndTheOrderIsRedelivered()
        {
            (await Record.ExceptionAsync(() => DeliverAsync(_provider))).ShouldBeOfType<IOException>();

            (await _orders.CountAsync()).ShouldBe(0);
            _orders.Reservations.ShouldBeEmpty();
            _orders.Publications.ShouldBeEmpty();
            (await Dispatcher.DrainAsync()).ShouldBe(0);
            (await _database.GetCollection<BsonDocument>(Collection).CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).ShouldBe(0);

            _orders.FailHandler = false;
            await DeliverAsync(_provider);
            await DeliverAsync(_provider);
        }

        public async Task ThenOnlyTheSuccessfulOrderAndItsMessagesAreCommitted()
        {
            _orders.HandlerCalls.ShouldBe(2);
            (await _orders.CountAsync()).ShouldBe(1);
            _orders.Reservations.ShouldHaveSingleItem().ShouldBe(1);
            _orders.Publications.ShouldHaveSingleItem();
        }

        public async Task GivenAFailurePublishingTheSecondMessage()
        {
            _orders = new Orders(_database) { FailPublication = true };
            await using (var first = _orders.BuildProvider())
            {
                await DeliverAsync(first);
            }

            (await _orders.CountAsync()).ShouldBe(1);
            _orders.Reservations.ShouldHaveSingleItem().ShouldBe(1);
            _failed = _orders.Publications.ShouldHaveSingleItem();
            _failed.Id.ShouldNotBe("order-1");
            _failed.Correlation.ShouldBe("conversation");
            _failed.Cause.ShouldBe("order-1");
        }

        public async Task WhenARestartedDispatcherRetriesAndTheOrderIsRedelivered()
        {
            _orders.FailPublication = false;
            _provider = _orders.BuildProvider();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (await Dispatcher.DrainAsync(timeout.Token) == 0)
            {
                await Task.Delay(10, timeout.Token);
            }

            await DeliverAsync(_provider);
        }

        public async Task ThenOnlyTheFailedPublicationIsRepeated()
        {
            _orders.HandlerCalls.ShouldBe(1);
            (await _orders.CountAsync()).ShouldBe(1);
            _orders.Reservations.ShouldHaveSingleItem();
            _orders.Publications.ShouldBe(new[] { _failed, _failed });
            (await Dispatcher.DrainAsync()).ShouldBe(0);
            (await NewStore(_database).PurgeAsync(Dispatcher.Owner, TimeSpan.Zero, 10, default)).ShouldBe(1);
        }

        public async Task GivenAnExistingOrder()
        {
            _orders = new Orders(_database);
            _provider = _orders.BuildProvider();
            await DeliverAsync(_provider);
        }

        public async Task WhenANewDeliveryReusesTheBusinessKey()
        {
            _error = await Record.ExceptionAsync(() => DeliverAsync(_provider, "different-delivery"));
        }

        public async Task ThenTheDuplicateKeyErrorReachesTheCaller()
        {
            _error.ShouldBeOfType<MongoWriteException>().WriteError.Category.ShouldBe(ServerErrorCategory.DuplicateKey);
            _orders.HandlerCalls.ShouldBe(2);
            (await _orders.CountAsync()).ShouldBe(1);
            _orders.Reservations.ShouldHaveSingleItem();
            _orders.Publications.ShouldHaveSingleItem();
        }

        public async Task GivenAPartiallySentBatchWithAnAbandonedLease()
        {
            _store = NewStore(_database);
            _other = NewStore(_database);
            await _store.InitializeAsync(default);
            await _other.InitializeAsync(default);
            _lookup = _other.ShouldBeAssignableTo<IOutboxReceiptLookup>();
            (await _lookup.IsCommittedAsync("orders", "one", default)).ShouldBeFalse();
            await using (var transaction = await _store.BeginAsync("orders", "one", default))
            {
                transaction.ShouldNotBeNull();
                (await _lookup.IsCommittedAsync("orders", "one", default)).ShouldBeFalse();
                await transaction.CommitAsync("batch", null, [], default);
            }
            (await _lookup.IsCommittedAsync("orders", "one", default)).ShouldBeTrue();
            (await _lookup.IsCommittedAsync("billing", "one", default)).ShouldBeFalse();
            (await _lookup.IsCommittedAsync("orders", "two", default)).ShouldBeFalse();
            var first = await _store.ClaimAsync("orders", "one", Lease, default);
            first.ShouldNotBeNull();
            (await _lookup.IsCommittedAsync("orders", "one", default)).ShouldBeTrue();
            (await _store.AdvanceAsync(first, 1, false, default)).ShouldBeTrue();
            (await _store.PurgeAsync("orders", TimeSpan.Zero, 10, default)).ShouldBe(0);
            await _store.DeferAsync(first, TimeSpan.Zero, default);

            _abandoned = (await _store.ClaimAsync("orders", "one", TimeSpan.FromMilliseconds(1), default))!;
            _abandoned.ShouldNotBeNull();
            _abandoned.NextIndex.ShouldBe(1);
        }

        public async Task WhenAnotherWorkerReclaimsTheBatch()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while ((_current = (await _other.ClaimAsync("orders", null, Lease, timeout.Token))!) is null)
            {
                await Task.Delay(10, timeout.Token);
            }
        }

        public async Task ThenOnlyTheNewWorkerCanCompleteAndPurgeTheBatch()
        {
            _current.Id.ShouldBe("one");
            _current.Payload.ShouldBe("batch");
            _current.NextIndex.ShouldBe(1);
            _current.LeaseId.ShouldNotBe(_abandoned.LeaseId);
            (await _store.AdvanceAsync(_abandoned, 2, true, default)).ShouldBeFalse();
            await _store.DeferAsync(_abandoned, TimeSpan.Zero, default);
            (await _store.ClaimAsync("orders", null, Lease, default)).ShouldBeNull();
            (await _other.AdvanceAsync(_current, 2, true, default)).ShouldBeTrue();
            (await _lookup.IsCommittedAsync("orders", "one", default)).ShouldBeTrue();
            (await _store.ClaimAsync("orders", null, Lease, default)).ShouldBeNull();
            (await _store.PurgeAsync("orders", TimeSpan.Zero, 10, default)).ShouldBe(1);
            (await _lookup.IsCommittedAsync("orders", "one", default)).ShouldBeFalse();
        }

        public async Task GivenPendingAndCompletedBatchesFromTwoOwners()
        {
            _store = NewStore(_database);
            await _store.InitializeAsync(default);
            await CommitAsync(_store, "orders", "one", null);
            await CommitAsync(_store, "orders", "two", null);
            await CommitAsync(_store, "billing", "one", null);
            await CommitAsync(_store, "orders", "undelivered", "batch");
        }

        public async Task WhenPurgingWithRetentionAndPageLimits()
        {
            _purged.Add(await _store.PurgeAsync("orders", TimeSpan.FromDays(1), 10, default));
            _purged.Add(await _store.PurgeAsync("orders", TimeSpan.Zero, 1, default));
            _purged.Add(await _store.PurgeAsync("orders", TimeSpan.Zero, 10, default));
            _purged.Add(await _store.PurgeAsync("billing", TimeSpan.Zero, 10, default));
        }

        public async Task ThenOnlyThePendingBatchCanBeClaimed()
        {
            _purged.ShouldBe(new[] { 0, 1, 1, 1 });
            (await _store.ClaimAsync("billing", null, TimeSpan.FromMinutes(1), default)).ShouldBeNull();
            var remaining = await _store.ClaimAsync("orders", null, TimeSpan.FromMinutes(1), default);
            remaining!.Id.ShouldBe("undelivered");
        }

        private OutboxRecoveryFixture? _recovery;

        internal OutboxRecoveryFixture CreateRecoveryFixture() => _recovery = new OutboxRecoveryFixture(() => NewStore(_database));
        internal OutboxWorkFixture CreateWorkFixture() => new(() => NewStore(_database));

        internal SavedContractFixture CreateContractFixture() => new(() => NewStore(_database));

        public ValueTask DisposeAsync() => _recovery?.DisposeAsync() ?? _provider?.DisposeAsync() ?? default;
    }

    public sealed class ClientFixture : IDisposable
    {
        private readonly Lazy<MongoClient> _client = new(() => new MongoClient(Environment.GetEnvironmentVariable(Variable)!));
        public MongoClient Client => _client.Value;
        public void Dispose()
        {
            if (_client.IsValueCreated)
            {
                _client.Value.Dispose();
            }
        }
    }

    private Task WithDatabaseAsync(DatabaseFixture scenario, Action test)
    {
        Skip.If(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)), $"Set {Variable} to run MongoDB outbox tests against a replica set.");
        // Keep pooled socket I/O on the thread pool across xUnit's per-test execution contexts.
        return Task.Run(() => RunOnReplicaAsync(scenario, test));
    }

    private async Task RunOnReplicaAsync(DatabaseFixture scenario, Action test)
    {
        var client = fixture.Client;
        var name = $"route66_outbox_test_{Guid.NewGuid():N}";
        var database = client.GetDatabase(name);
        try
        {
            await database.CreateCollectionAsync("orders");
            await using (scenario)
            {
                scenario.UseDatabase(database);
                test();
            }
        }
        finally
        {
            await client.DropDatabaseAsync(name);
        }
    }

    private static IOutboxStore NewStore(IMongoDatabase database) => new MongoDbOutboxStore(database, Collection);

    private static async Task CommitAsync(IOutboxStore store, string owner, string id, string? payload)
    {
        await using var transaction = await store.BeginAsync(owner, id, default);
        transaction.ShouldNotBeNull();
        await transaction.CommitAsync(payload, null, [], default);
    }

    private static async Task DeliverAsync(IServiceProvider provider, string id = "order-1")
    {
        using var incoming = MessageScope.BeginSendingAs(new MessageMetadata(id, "conversation", null));
        await provider.GetRequiredService<ICommandRouter>().SendAsync(new PlaceOrder(42));
    }

    public sealed record PlaceOrder(int Id) : ICommand;
    public sealed record Reserve(int Id) : ICommand;
    public sealed record Placed(int Id) : IEvent;
    private sealed record Publication(string Id, string Correlation, string? Cause);

    private sealed class Orders(IMongoDatabase database) : ICommandHandler<Reserve>, IEventHandler<Placed>
    {
        public bool FailHandler { get; set; }
        public bool FailPublication { get; set; }
        public int HandlerCalls { get; set; }
        public List<long> Reservations { get; } = new();
        public List<Publication> Publications { get; } = new();

        public ServiceProvider BuildProvider()
        {
            var services = new ServiceCollection();
            services.AddSingleton(this);
            services.AddSingleton<ICommandHandler<Reserve>>(this);
            services.AddSingleton<IEventHandler<Placed>>(this);
            services.AddScoped<ICommandHandler<PlaceOrder>, PlaceHandler>();
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:orders");
                routes.UseDirect(direct =>
                {
                    direct.Send<PlaceOrder>();
                    direct.Send<Reserve>();
                    direct.Publish<Placed>();
                });
                routes.UseOutbox(options =>
                {
                    options.For<PlaceOrder>();
                    options.UseMongoDbStore(database, o => o.CollectionName = Collection).EnsureCreated();

                    options.RetryDelay = TimeSpan.FromMilliseconds(1);
                });
            });
            return services.BuildServiceProvider(validateScopes: true);
        }

        public Task<long> CountAsync() =>
            database.GetCollection<BsonDocument>("orders").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty);

        public async Task HandleAsync(IMessageContext<Reserve> context, CancellationToken token)
        {
            // A read outside the handler's session only sees committed business data.
            Reservations.Add(await CountAsync());
        }

        public Task HandleAsync(IMessageContext<Placed> context, CancellationToken token)
        {
            Publications.Add(new Publication(context.MessageId, context.CorrelationId, context.CausationId));
            return FailPublication ? Task.FromException(new IOException("Publication failed")) : Task.CompletedTask;
        }
    }

    private sealed class PlaceHandler(Orders orders, IMongoDbOutboxSession session) : ICommandHandler<PlaceOrder>
    {
        public async Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken token)
        {
            orders.HandlerCalls++;
            session.Session.IsInTransaction.ShouldBeTrue();
            await session.Database.GetCollection<BsonDocument>("orders").InsertOneAsync(
                session.Session, new BsonDocument("_id", context.Message.Id), cancellationToken: token);
            await context.SendAsync(new Reserve(context.Message.Id), token);
            await context.PublishAsync(new Placed(context.Message.Id), token);
            if (orders.FailHandler)
            {
                throw new IOException("Rollback requested");
            }
        }
    }
}
