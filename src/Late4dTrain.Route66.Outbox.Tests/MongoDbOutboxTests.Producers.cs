using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Outbox.MongoDb;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Outbox.Tests;

public partial class MongoDbOutboxTests
{
    [SkippableTheory]
    [AutoData]
    public Task BorrowedProducer_StagesWithoutOwningTheSession(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenAProducerWithProvisionedStorage())
                .When(_ => scenario.WhenAnAbortedStageIsRetriedAndCommitted())
                .Then(_ => scenario.ThenTheCallerControlsCommitAndPollingDeliversTheBatch())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task ProducerReservations_RequireAnActiveTransactionOnTheConfiguredClient(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenAProducerWithProvisionedStorage())
                .When(_ => scenario.WhenStagingWithAnInactiveOrForeignSession())
                .Then(_ => scenario.ThenNoProducerCallbackOrOperationWasRecorded())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task ProducerSchedules_RetainTheLedgerUntilTheLastChildFinishes(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenAProducerWithProvisionedStorage())
                .When(_ => scenario.WhenCommittingAnImmediateAndFutureMessage())
                .Then(_ => scenario.ThenAScheduleSurvivesCleanupAndRolledBackCancellation())
                .And(_ => scenario.AndCancellationAllowsExpiryButCannotCancelALaterGeneration())
                .BDDfy();
        });

    [SkippableTheory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public Task IncompleteReceiptsCannotBeClaimedOrPurged(bool arrays, DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenReceiptsWithIncompleteAccounting(arrays))
                .When(_ => scenario.WhenReinitializingTheCollection())
                .Then(_ => scenario.ThenIncompleteReceiptsAreNeitherDeliveredNorPurged())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task ScheduledHandlerWork_FencesExpiredLeasesAndCannotBeCancelledAfterDeferral(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenAReceiptWithTwoScheduledChildrenAndNoImmediateBatch())
                .When(_ => scenario.WhenAnOverdueChildLosesItsLeaseAndIsDeferred())
                .Then(_ => scenario.ThenOnlyTheLastTerminalChildStartsRetention())
                .BDDfy();
        });

    public sealed partial class DatabaseFixture
    {
        private const string Key = "submit";
        private const string Fingerprint = "order-v1";
        private static readonly TransactionOptions TransactionOptions = new(
            readConcern: ReadConcern.Snapshot, writeConcern: WriteConcern.WMajority);
        private int _submissions;
        private ProducerResult _result = null!;
        private IProducerOutbox Producer => _provider.GetRequiredService<IProducerOutbox>();

        public async Task GivenAProducerWithProvisionedStorage()
        {
            _orders = new Orders(_database);
            var services = new ServiceCollection();
            services.AddSingleton<ICommandHandler<Reserve>>(_orders);
            services.AddSingleton<IEventHandler<Placed>>(_orders);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:orders");
                routes.UseDirect(direct =>
                {
                    direct.Send<Reserve>();
                    direct.Publish<Placed>();
                });
                routes.UseOutbox(options =>
                {
                    options.ProducerOnly = true;
                    options.UseMongoDbStore(_database, o => o.CollectionName = Collection).EnsureCreated();
                });
            });
            _provider = services.BuildServiceProvider(validateScopes: true);
            _other = NewStore(_database);
            (await Dispatcher.DrainAsync()).ShouldBe(0);
        }

        private async Task SubmitAsync(IOutboxWriter writer, CancellationToken token)
        {
            _submissions++;
            var mongo = writer.GetRequired<IMongoDbOutboxSession>();
            mongo.Session.IsInTransaction.ShouldBeTrue();
            await mongo.Database.GetCollection<BsonDocument>("orders")
                .InsertOneAsync(mongo.Session, new BsonDocument("_id", 42), cancellationToken: token);
            await writer.SendAsync(new Reserve(42), token);
            await writer.SchedulePublishAsync(new Placed(42), DateTimeOffset.UtcNow.AddHours(1), token);
        }

        public async Task WhenAnAbortedStageIsRetriedAndCommitted()
        {
            using var session = await _database.Client.StartSessionAsync();
            foreach (var abort in new[] { true, false })
            {
                session.StartTransaction(TransactionOptions);
                _result = await Producer.StageAsync(session, Key, Fingerprint, SubmitAsync);
                _result.Status.ShouldBe(ProducerStatus.Staged);
                session.IsInTransaction.ShouldBeTrue();
                (await _orders.CountAsync()).ShouldBe(0);
                (await Producer.FindAsync(Key, Fingerprint)).ShouldBeNull();
                (await Dispatcher.DrainAsync()).ShouldBe(0);
                if (abort)
                {
                    await session.AbortTransactionAsync();
                    (await Producer.FindAsync(Key, Fingerprint)).ShouldBeNull();
                    (await _orders.CountAsync()).ShouldBe(0);
                }
                else
                {
                    await session.CommitTransactionAsync();
                }
            }

            session.StartTransaction(TransactionOptions);
            await Assert.ThrowsAsync<ProducerConflictException>(() => Producer.StageAsync(session, Key, Fingerprint, SubmitAsync));
            await session.AbortTransactionAsync();
        }

        public async Task ThenTheCallerControlsCommitAndPollingDeliversTheBatch()
        {
            _submissions.ShouldBe(2);
            (await _orders.CountAsync()).ShouldBe(1);
            _orders.Reservations.ShouldBeEmpty();
            var found = (await Producer.FindAsync(Key, Fingerprint)).ShouldNotBeNull();
            found.MessageIds.ShouldBe(_result.MessageIds);
            found.Schedules.ShouldBe(_result.Schedules);
            (await Dispatcher.DrainAsync()).ShouldBe(1);
            _orders.Reservations.ShouldHaveSingleItem().ShouldBe(1);
            _orders.Publications.ShouldBeEmpty();
        }

        public async Task WhenStagingWithAnInactiveOrForeignSession()
        {
            using var inactive = await _database.Client.StartSessionAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => Producer.StageAsync(inactive, Key, Fingerprint, SubmitAsync));
            using var other = new MongoClient(Environment.GetEnvironmentVariable(Variable)!);
            using var foreign = await other.StartSessionAsync();
            foreign.StartTransaction(TransactionOptions);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Producer.StageAsync(foreign, Key, Fingerprint, SubmitAsync));
            foreign.IsInTransaction.ShouldBeTrue();
            await foreign.AbortTransactionAsync();
        }

        public async Task ThenNoProducerCallbackOrOperationWasRecorded()
        {
            _submissions.ShouldBe(0);
            (await Producer.FindAsync(Key, Fingerprint)).ShouldBeNull();
            (await Dispatcher.DrainAsync()).ShouldBe(0);
        }

        public async Task WhenCommittingAnImmediateAndFutureMessage()
        {
            await Assert.ThrowsAsync<IOException>(() => Producer.ExecuteAsync(Key, Fingerprint, async (writer, token) =>
            {
                await SubmitAsync(writer, token);
                throw new IOException("Roll back the submission");
            }));
            (await _orders.CountAsync()).ShouldBe(0);
            (await Producer.FindAsync(Key, Fingerprint)).ShouldBeNull();
            _result = await Producer.ExecuteAsync(Key, Fingerprint, SubmitAsync);
            _result.Status.ShouldBe(ProducerStatus.Committed);
            _orders.Reservations.ShouldHaveSingleItem().ShouldBe(1);
            _orders.Publications.ShouldBeEmpty();
        }

        public async Task ThenAScheduleSurvivesCleanupAndRolledBackCancellation()
        {
            var handle = _result.Schedules.ShouldHaveSingleItem();
            await _other.InitializeAsync(default);
            using var session = await _database.Client.StartSessionAsync();
            session.StartTransaction(TransactionOptions);
            await Producer.StageAsync(session, "cancel", "cancel-v1", async (writer, token) =>
                (await writer.CancelAsync(handle, token)).ShouldBeTrue());
            await session.AbortTransactionAsync();
            (await _other.PurgeAsync(Dispatcher.Owner, TimeSpan.Zero, 20, default)).ShouldBe(0);
            var duplicate = await Producer.ExecuteAsync(Key, Fingerprint, SubmitAsync);
            duplicate.Status.ShouldBe(ProducerStatus.AlreadyCommitted);
            duplicate.Schedules.ShouldBe(_result.Schedules);
            duplicate.MessageIds.ShouldBe(_result.MessageIds);
            await Assert.ThrowsAsync<ProducerConflictException>(() => Producer.ExecuteAsync(Key, "changed", SubmitAsync));
            _submissions.ShouldBe(2);
        }

        public async Task AndCancellationAllowsExpiryButCannotCancelALaterGeneration()
        {
            var old = _result.Schedules.ShouldHaveSingleItem();
            (await Producer.CancelAsync(old)).ShouldBeTrue();
            (await Producer.CancelAsync(old)).ShouldBeFalse();
            (await _other.PurgeAsync(Dispatcher.Owner, TimeSpan.Zero, 20, default)).ShouldBe(1);
            (await Producer.FindAsync(Key, Fingerprint)).ShouldBeNull();
            var next = await Producer.ExecuteAsync(Key, Fingerprint, async (writer, token) =>
            {
                await writer.SchedulePublishAsync(new Placed(42), DateTimeOffset.UtcNow.AddHours(1), token);
            });
            var current = next.Schedules.ShouldHaveSingleItem();
            current.ShouldNotBe(old);
            (await Producer.CancelAsync(old)).ShouldBeFalse();
            (await _other.PurgeAsync(Dispatcher.Owner, TimeSpan.Zero, 20, default)).ShouldBe(0);
            (await Producer.CancelAsync(current)).ShouldBeTrue();
            (await _other.PurgeAsync(Dispatcher.Owner, TimeSpan.Zero, 20, default)).ShouldBe(1);
        }

        public async Task GivenReceiptsWithIncompleteAccounting(bool arrays)
        {
            _store = NewStore(_database);
            await _store.InitializeAsync(default);
            await CommitAsync(_store, "orders", "pending", "batch");
            await CommitAsync(_store, "orders", "completed", null);
            await using (var receipt = (await _store.BeginAsync("orders", "handler", default)).ShouldNotBeNull())
            {
                var schedule = new OutboxSchedule("child", "batch", DateTimeOffset.UtcNow.AddMinutes(-1));
                await receipt.CommitAsync(null, null, [schedule], default);
            }

            var collection = _database.GetCollection<BsonDocument>(Collection);
            var update = Builders<BsonDocument>.Update;
            foreach (var (id, field) in new[] { ("pending", "outstanding"), ("completed", "reservationId"), ("child", "parentReservationId") })
            {
                var filter = Builders<BsonDocument>.Filter.Eq("_id.id", id);
                var document = await collection.Find(filter).SingleAsync();
                await collection.UpdateOneAsync(filter,
                    arrays ? update.Set(field, new BsonArray { document[field] }) : update.Unset(field));
            }
        }

        public Task WhenReinitializingTheCollection() => _store.InitializeAsync(default);

        public async Task ThenIncompleteReceiptsAreNeitherDeliveredNorPurged()
        {
            var lookup = _store.ShouldBeAssignableTo<IOutboxReceiptLookup>();
            (await lookup.IsCommittedAsync("orders", "pending", default)).ShouldBeFalse();
            (await lookup.IsCommittedAsync("orders", "completed", default)).ShouldBeFalse();
            (await lookup.IsCommittedAsync("orders", "handler", default)).ShouldBeTrue();
            (await _store.ClaimAsync("orders", null, Lease, default)).ShouldBeNull();
            (await _store.PurgeAsync("orders", TimeSpan.Zero, 10, default)).ShouldBe(0);
            (await _database.GetCollection<BsonDocument>(Collection).CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).ShouldBe(4);
        }

        public async Task GivenAReceiptWithTwoScheduledChildrenAndNoImmediateBatch()
        {
            _store = NewStore(_database);
            _other = NewStore(_database);
            await _store.InitializeAsync(default);
            _lookup = _other.ShouldBeAssignableTo<IOutboxReceiptLookup>();
            var due = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds()).AddTicks(1);
            await using var receipt = (await _store.BeginAsync("orders", "handler", default)).ShouldNotBeNull();
            await receipt.CommitAsync(null, null, new[]
            {
                new OutboxSchedule("past", "first", due),
                new OutboxSchedule("future", "second", due.AddHours(1))
            }, default);
            (await _lookup.IsCommittedAsync("orders", "handler", default)).ShouldBeTrue();
            (await _other.BeginAsync("orders", "handler", default)).ShouldBeNull();
            (await _other.PurgeAsync("orders", TimeSpan.Zero, 10, default)).ShouldBe(0);
            _abandoned = (await _store.ClaimAsync("orders", null, TimeSpan.FromMilliseconds(1), default)).ShouldNotBeNull();
            _abandoned.Id.ShouldBe("past");
            _abandoned.DueAt.ShouldBe(DateTimeOffset.FromUnixTimeMilliseconds(due.ToUnixTimeMilliseconds() + 1));
        }

        public async Task WhenAnOverdueChildLosesItsLeaseAndIsDeferred()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var retry = await ReclaimAsync(timeout.Token);
            (await _store.AdvanceAsync(_abandoned, 1, true, default)).ShouldBeFalse();
            await _other.DeferAsync(retry, TimeSpan.FromMilliseconds(100), default);
            var schedules = _store.ShouldBeAssignableTo<IProducerOutboxStore>();
            (await schedules.CancelAsync("orders", "past", default)).ShouldBeFalse();
            (await schedules.CancelAsync("billing", "future", default)).ShouldBeFalse();
            _current = await ReclaimAsync(timeout.Token);
            _current.Id.ShouldBe("past");
            _current.DueAt.ShouldBe(_abandoned.DueAt);
            (await _other.AdvanceAsync(_current, 1, true, default)).ShouldBeTrue();
            (await _other.AdvanceAsync(_current, 1, true, default)).ShouldBeFalse();
        }

        private async Task<OutboxBatch> ReclaimAsync(CancellationToken token)
        {
            while (true)
            {
                var batch = await _other.ClaimAsync("orders", null, Lease, token);
                if (batch is not null)
                {
                    return batch;
                }
                await Task.Delay(10, token);
            }
        }

        public async Task ThenOnlyTheLastTerminalChildStartsRetention()
        {
            (await _lookup.IsCommittedAsync("orders", "handler", default)).ShouldBeTrue();
            (await _other.PurgeAsync("orders", TimeSpan.Zero, 10, default)).ShouldBe(0);
            var schedules = _store.ShouldBeAssignableTo<IProducerOutboxStore>();
            (await schedules.CancelAsync("orders", "future", default)).ShouldBeTrue();
            (await _other.PurgeAsync("orders", TimeSpan.FromDays(1), 10, default)).ShouldBe(0);
            (await _other.PurgeAsync("orders", TimeSpan.Zero, 10, default)).ShouldBe(1);
            (await _lookup.IsCommittedAsync("orders", "handler", default)).ShouldBeFalse();
        }
    }
}
