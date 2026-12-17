using System.Reflection;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Inbox.MongoDb;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox.MongoDb;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Inbox.Tests;

[Trait("Category", "Integration")]
public class MongoDbInboxTests(MongoDbInboxTests.ClientFixture fixture) : IClassFixture<MongoDbInboxTests.ClientFixture>
{
    private const string Variable = "ROUTE66_INBOX_MONGODB_CONNECTION_STRING";
    private const string Receipts = "incoming";

    [SkippableTheory]
    [AutoData]
    public Task FailedHandler_RollsBackTheOrderAndReceiptButLeavesInlineNotificationsVisible(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenTheHandlerFailsAfterPublishing())
                .When(_ => scenario.WhenTheDeliveryFailsAndIsRetried())
                .Then(_ => scenario.ThenOnlyTheSecondAttemptCommits())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task CancellationAfterTheInsert_AbortsTheTransactionEvenWhenTheHandlerReturns(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenCancellationAfterPublishing())
                .When(_ => scenario.WhenTheOrderIsCancelledAndRedelivered())
                .Then(_ => scenario.ThenOnlyTheSecondAttemptCommits())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task LocalRetry_EnlistsTheNewAttemptAndCommitsOnlyItsWrite(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenTheFirstAttemptFailsWithLocalRetriesEnabled())
                .When(_ => scenario.WhenTheOrderIsDeliveredTwice())
                .Then(_ => scenario.ThenOnlyTheSecondAttemptCommits())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task AReceipt_SurvivesRestartAndIsScopedToTheReceivingApplication(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenAnOrderWasProcessedBeforeShutdown())
                .When(_ => scenario.WhenTheDeliveryIsRepeatedAfterRestartAndInAnotherApplication())
                .Then(_ => scenario.ThenEachApplicationHandlesTheDeliveryOnce())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task AnUnrelatedUniqueKeyFailure_IsNotMistakenForAnInboxDuplicate(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenAnExistingOrder())
                .When(_ => scenario.WhenAnotherMessageReusesTheOrderKey())
                .Then(_ => scenario.ThenTheErrorIsReportedAndTheMessageCanBeCorrected())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task PurgingTheConflictingReceiptBeforeVerification_AllowsAFreshReservation(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenTheConflictingReceiptExpiresBeforeVerification())
                .When(_ => scenario.WhenAnotherReplicaReservesTheSameMessage())
                .Then(_ => scenario.ThenOnlyTheFreshReceiptIsCommitted())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task AUniqueIndexOnTheInboxItself_DoesNotStartWaitingForAnUnrelatedKey(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenAUniqueIndexOnTheReceiptOwner())
                .When(_ => scenario.WhenTheReplicaReservesADifferentMessageForTheOwner())
                .Then(_ => scenario.ThenTheConflictIsReportedWithoutRetrying())
                .BDDfy();
        });

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ALocallyVisibleReceipt_RequiresMajorityConfirmationOrCancellation(bool cancel) => WithDatabaseAsync(async db =>
    {
        var orders = new Orders(db);
        var store = new MongoDbInboxStore(orders.Database, Receipts);
        await store.InitializeAsync(default);
        await using (var first = await store.BeginAsync("owner", "same", default))
        {
            Assert.NotNull(first);
            await first.CommitAsync(default);
        }

        // A single-node replica set normally sees the commit immediately. Hide the first
        // majority read while letting MongoDB enforce the real _id constraint.
        var reads = new List<ReadConcern>();
        var localRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var database = ReceiptInterceptor.Wrap(orders.Database, concern =>
        {
            reads.Add(concern);
            if (concern.Equals(ReadConcern.Local))
            {
                localRead.TrySetResult();
            }

            return concern.Equals(ReadConcern.Majority) && (cancel || reads.Count == 1);
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var competing = new MongoDbInboxStore(database, Receipts).BeginAsync("owner", "same", timeout.Token);
        if (cancel)
        {
            await localRead.Task.WaitAsync(timeout.Token);
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => competing);
        }
        else
        {
            Assert.Null(await competing);
            Assert.Equal(new[] { ReadConcern.Majority, ReadConcern.Local, ReadConcern.Majority }, reads);
        }

        Assert.Equal(1, await orders.ReceiptCountAsync());
    });

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ConcurrentReservation_RequiresProofOfCommitBeforeSkipping(bool commit) => WithDatabaseAsync(async db =>
    {
        var orders = new Orders(db);
        await using var provider = orders.Build();
        await using var replica = orders.Build();
        var firstStore = provider.GetRequiredService<IInboxStore>();
        var secondStore = replica.GetRequiredService<IInboxStore>();
        var owner = provider.GetRequiredService<InboxMaintenance>().Owner;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        await firstStore.InitializeAsync(token);
        var lookup = Assert.IsAssignableFrom<IInboxReceiptLookup>(secondStore);
        Assert.False(await lookup.IsCommittedAsync(owner, "same", token));
        Task<IInboxTransaction?> competing;
        await using (var first = await firstStore.BeginAsync(owner, "same", token))
        {
            Assert.NotNull(first);
            Assert.False(await lookup.IsCommittedAsync(owner, "same", token));
            competing = secondStore.BeginAsync(owner, "same", token);
            // Perform a round trip with the first transaction still open.
            Assert.Equal(0, await secondStore.PurgeAsync(owner, TimeSpan.Zero, 10, token));
            Assert.False(competing.IsCompletedSuccessfully);
            if (commit)
            {
                await first.CommitAsync(token);
            }
        }

        await using var next = await competing;
        if (commit)
        {
            Assert.Null(next);
        }
        else
        {
            Assert.NotNull(next);
            await next.CommitAsync(token);
        }

        Assert.True(await lookup.IsCommittedAsync(owner, "same", token));
        Assert.False(await lookup.IsCommittedAsync("other", "same", token));
        Assert.False(await lookup.IsCommittedAsync(owner, "other", token));
        Assert.Equal(1, await orders.ReceiptCountAsync());
    });

    [SkippableTheory]
    [InlineData("completedAt")]
    [InlineData("owner")]
    [InlineData("id")]
    [InlineData("reservation")]
    public Task MalformedReceiptsDoNotDistortExpiryOrBlockCleanup(string field) => WithDatabaseAsync(async database =>
    {
        using var store = new MongoDbInboxStore(database, Receipts);
        await store.InitializeAsync(default);
        await using var valid = (await store.BeginAsync("owner", "valid", default)).ShouldNotBeNull();
        await valid.CommitAsync(default);
        var receipts = database.GetCollection<BsonDocument>(Receipts);
        await receipts.InsertOneAsync(new BsonDocument
        {
            ["_id"] = new BsonDocument
            {
                ["owner"] = field == "owner" ? new BsonArray { "owner", "foreign" } : new BsonString("owner"),
                ["id"] = field == "id" ? new BsonArray { "broken" } : new BsonString("broken")
            },
            ["reservation"] = field == "reservation" ? new BsonArray { ObjectId.GenerateNewId() } : new BsonObjectId(ObjectId.GenerateNewId()),
            ["completedAt"] = field == "completedAt" ? new BsonArray { DateTime.UnixEpoch } : new BsonDateTime(DateTime.UnixEpoch)
        });
        var sample = await store.ReadWorkAsync("owner", TimeSpan.Zero, default);
        sample.Expired.ShouldBe(1);
        sample.OldestExpired.ShouldNotBe(DateTimeOffset.UnixEpoch);
        (await store.PurgeAsync("owner", TimeSpan.Zero, 10, default)).ShouldBe(1);
        (await store.IsCommittedAsync("owner", "valid", default)).ShouldBeFalse();
        (await receipts.CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("_id.id", "broken"))).ShouldBe(1L);
    });

    [SkippableTheory]
    [AutoData]
    public Task Purge_RespectsRetentionBatchSizeAndApplicationOwnership(DatabaseFixture scenario) =>
        WithDatabaseAsync(scenario, () =>
        {
            this.Given(_ => scenario.GivenReceiptsForTwoApplications())
                .When(_ => scenario.WhenOneApplicationPurgesWithRetentionAndPageLimits())
                .Then(_ => scenario.ThenOnlyTheOtherApplicationStillSkipsTheMessage())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task AnInboxCannotWaitForItsParentOutboxOnTheSameCollection(Guid id) =>
        WithDatabaseAsync(async database =>
        {
            await using var scenario = new SharedCollection(database, id.ToString("N"));
            this.Given(_ => scenario.GivenAnUncommittedOutboxReceipt())
                .When(_ => scenario.WhenAnInboxTriesToReserveIt())
                .Then(_ => scenario.ThenTheGuardRejectsTheNestedCall())
                .And(_ => scenario.ThenRedeliveryAfterRollbackCanCommit())
                .BDDfy();
        });

    private sealed class SharedCollection(IMongoDatabase database, string id) : IAsyncDisposable
    {
        private const string Owner = "consumer";
        private readonly MongoDbInboxStore _inbox = new(database, Receipts);
        private readonly MongoDbOutboxStore _outbox = new(database, Receipts);
        private Outbox.IOutboxTransaction? _parent;
        private Exception? _error;

        public async Task GivenAnUncommittedOutboxReceipt()
        {
            await _outbox.InitializeAsync(default);
            await _inbox.InitializeAsync(default);
            _parent = await _outbox.BeginAsync(Owner, id, default);
            _parent.ShouldNotBeNull();
        }

        public async Task WhenAnInboxTriesToReserveIt()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var reservation = new DeliveryReservation(_outbox.ReservationDomain, Owner, id);
            _error = await Record.ExceptionAsync(async () =>
            {
                DeliveryReservation.CheckAvailable(_inbox.ReservationDomain, Owner, id);
                await using var child = await _inbox.BeginAsync(Owner, id, deadline.Token);
            });
        }

        public void ThenTheGuardRejectsTheNestedCall() =>
            _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("reserved by its caller");

        public async Task ThenRedeliveryAfterRollbackCanCommit()
        {
            await _parent!.DisposeAsync();
            _parent = null;
            await using var next = await _inbox.BeginAsync(Owner, id, default);
            await next.ShouldNotBeNull().CommitAsync(default);
            (await _inbox.IsCommittedAsync(Owner, id, default)).ShouldBeTrue();
        }

        public async ValueTask DisposeAsync()
        {
            if (_parent is not null)
            {
                await _parent.DisposeAsync();
            }
            _inbox.Dispose();
            _outbox.Dispose();
        }
    }

    public sealed class DatabaseFixture : IAsyncDisposable
    {
        private Orders _orders = null!;
        private ServiceProvider _provider = null!;
        private readonly CancellationTokenSource _stopping = new();
        private MongoDbInboxStore _store = null!;
        private MongoDbInboxStore _replica = null!;
        private int _conflicts;
        private int _purged;
        private Exception? _failure;
        private readonly List<int> _pageSizes = new();

        internal void UseDatabase(IMongoDatabase database) => _orders = new Orders(database);

        public async ValueTask DisposeAsync()
        {
            _stopping.Dispose();
            if (_provider is not null)
            {
                await _provider.DisposeAsync();
            }
        }

        public void GivenTheHandlerFailsAfterPublishing()
        {
            _provider = _orders.Build();
            _orders.AfterPublish = () => throw new IOException("Rollback requested");
        }

        public async Task WhenTheDeliveryFailsAndIsRetried()
        {
            (await Record.ExceptionAsync(() => DeliverAsync(_provider))).ShouldBeOfType<IOException>();
            await ThenTheWriteAndReceiptAreRolledBack();
            _orders.Notifications.ShouldHaveSingleItem().ShouldBe(42);

            _orders.AfterPublish = null;
            await WhenTheOrderIsDeliveredTwice();
        }

        public void GivenCancellationAfterPublishing()
        {
            _provider = _orders.Build(retry: true);
            _orders.AfterPublish = _stopping.Cancel;
        }

        public async Task WhenTheOrderIsCancelledAndRedelivered()
        {
            await Should.ThrowAsync<OperationCanceledException>(() => DeliverAsync(_provider, token: _stopping.Token));
            _orders.Attempts.ShouldBe(1);
            await ThenTheWriteAndReceiptAreRolledBack();

            _orders.AfterPublish = null;
            await DeliverAsync(_provider);
        }

        private async Task ThenTheWriteAndReceiptAreRolledBack()
        {
            (await _orders.ReadAsync()).ShouldBeEmpty();
            (await _orders.ReceiptCountAsync()).ShouldBe(0);
        }

        public void GivenTheFirstAttemptFailsWithLocalRetriesEnabled()
        {
            _provider = _orders.Build(retry: true);
            _orders.AfterPublish = () =>
            {
                if (_orders.Attempts == 1)
                {
                    throw new IOException("Retry this delivery");
                }
            };
        }

        public async Task WhenTheOrderIsDeliveredTwice()
        {
            await DeliverAsync(_provider);
            await DeliverAsync(_provider);
        }

        public async Task ThenOnlyTheSecondAttemptCommits()
        {
            _orders.Attempts.ShouldBe(2);
            (await _orders.ReadAsync()).ShouldHaveSingleItem()["attempt"].AsInt32.ShouldBe(2);
            (await _orders.ReceiptCountAsync()).ShouldBe(1);
            _orders.Notifications.ShouldBe(new[] { 42, 42 });
        }

        public async Task GivenAnOrderWasProcessedBeforeShutdown()
        {
            await using var first = _orders.Build();
            await DeliverAsync(first);
        }

        public async Task WhenTheDeliveryIsRepeatedAfterRestartAndInAnotherApplication()
        {
            _provider = _orders.Build();
            await DeliverAsync(_provider);
            _orders.Attempts.ShouldBe(1);
            (await _orders.ReadAsync()).ShouldHaveSingleItem()["_id"].AsInt32.ShouldBe(42);

            await using var other = _orders.Build(source: "urn:billing");
            await DeliverAsync(other, orderId: 43);
            await DeliverAsync(other, orderId: 43);
        }

        public async Task ThenEachApplicationHandlesTheDeliveryOnce()
        {
            _orders.Attempts.ShouldBe(2);
            await ThenBothOrdersHaveReceipts();
        }

        public async Task GivenAnExistingOrder()
        {
            _provider = _orders.Build();
            await DeliverAsync(_provider);
        }

        public async Task WhenAnotherMessageReusesTheOrderKey()
        {
            _failure = await Record.ExceptionAsync(() => DeliverAsync(_provider, id: "order-2"));
        }

        public async Task ThenTheErrorIsReportedAndTheMessageCanBeCorrected()
        {
            _failure.ShouldBeOfType<MongoWriteException>().WriteError.Category.ShouldBe(ServerErrorCategory.DuplicateKey);
            (await _orders.ReceiptCountAsync()).ShouldBe(1);
            (await _orders.ReadAsync()).ShouldHaveSingleItem();
            await DeliverAsync(_provider, id: "order-2", orderId: 43);
            await ThenBothOrdersHaveReceipts();
        }

        private async Task ThenBothOrdersHaveReceipts()
        {
            _orders.Notifications.ShouldBe(new[] { 42, 43 });
            (await _orders.ReceiptCountAsync()).ShouldBe(2);
        }

        private async Task CommitFirstReceiptAsync()
        {
            await using var first = await _store.BeginAsync("owner", "first", _stopping.Token);
            await first.ShouldNotBeNull().CommitAsync(_stopping.Token);
        }

        public async Task GivenTheConflictingReceiptExpiresBeforeVerification()
        {
            _stopping.CancelAfter(TimeSpan.FromSeconds(10));
            _store = new MongoDbInboxStore(_orders.Database, Receipts);
            await _store.InitializeAsync(_stopping.Token);
            await CommitFirstReceiptAsync();

            // Run cleanup after a real duplicate insert, before the store checks the receipt.
            var database = ReceiptInterceptor.Wrap(_orders.Database, onDuplicate: async () =>
            {
                _purged += await _store.PurgeAsync("owner", TimeSpan.Zero, 1, _stopping.Token);
            });
            _replica = new MongoDbInboxStore(database, Receipts);
        }

        public async Task WhenAnotherReplicaReservesTheSameMessage()
        {
            await using var fresh = await _replica.BeginAsync("owner", "first", _stopping.Token);
            _purged.ShouldBe(1);
            await fresh.ShouldNotBeNull().CommitAsync(_stopping.Token);
        }

        public async Task ThenOnlyTheFreshReceiptIsCommitted()
        {
            (await _store.BeginAsync("owner", "first", _stopping.Token)).ShouldBeNull();
            (await _orders.ReceiptCountAsync()).ShouldBe(1);
        }

        public async Task GivenAUniqueIndexOnTheReceiptOwner()
        {
            _store = new MongoDbInboxStore(_orders.Database, Receipts);
            await _store.InitializeAsync(default);
            await _orders.Database.GetCollection<BsonDocument>(Receipts).Indexes.CreateOneAsync(
                new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("_id.owner"),
                    new CreateIndexOptions { Unique = true }));
            await CommitFirstReceiptAsync();

            var database = ReceiptInterceptor.Wrap(_orders.Database, onDuplicate: () =>
            {
                _conflicts++;
                return Task.CompletedTask;
            });
            _replica = new MongoDbInboxStore(database, Receipts);
        }

        public async Task WhenTheReplicaReservesADifferentMessageForTheOwner()
        {
            _stopping.CancelAfter(TimeSpan.FromSeconds(10));
            _failure = await Record.ExceptionAsync(() => _replica.BeginAsync("owner", "other", _stopping.Token));
        }

        public async Task ThenTheConflictIsReportedWithoutRetrying()
        {
            _failure.ShouldBeOfType<MongoWriteException>().WriteError.Category.ShouldBe(ServerErrorCategory.DuplicateKey);
            _conflicts.ShouldBe(1);
            (await _orders.ReceiptCountAsync()).ShouldBe(1);
        }

        public async Task GivenReceiptsForTwoApplications()
        {
            _provider = _orders.Build();
            await using var other = _orders.Build(source: "urn:billing");
            await DeliverAsync(_provider);
            await DeliverAsync(_provider, id: "order-2", orderId: 43);
            await DeliverAsync(other, orderId: 44);
        }

        public async Task WhenOneApplicationPurgesWithRetentionAndPageLimits()
        {
            var owner = _provider.GetRequiredService<InboxMaintenance>().Owner;
            var store = _provider.GetRequiredService<IInboxStore>();
            var sample = await ((IInboxWorkQuery)store).ReadWorkAsync(owner, TimeSpan.Zero, default);
            sample.Expired.ShouldBe(2);
            sample.OldestExpired.ShouldNotBeNull();
            _pageSizes.Add(await store.PurgeAsync(owner, TimeSpan.FromHours(1), 10, default));
            _pageSizes.Add(await store.PurgeAsync(owner, TimeSpan.Zero, 1, default));
            _pageSizes.Add(await store.PurgeAsync(owner, TimeSpan.Zero, 10, default));
            _pageSizes.Add(await store.PurgeAsync(owner, TimeSpan.Zero, 10, default));
        }

        public async Task ThenOnlyTheOtherApplicationStillSkipsTheMessage()
        {
            _pageSizes.ShouldBe(new[] { 0, 1, 1, 0 });
            (await _orders.ReceiptCountAsync()).ShouldBe(1);

            await using var other = _orders.Build(source: "urn:billing");
            await DeliverAsync(other, orderId: 44);
            await DeliverAsync(_provider, orderId: 45);
            _orders.Notifications.ShouldBe(new[] { 42, 43, 44, 45 });
        }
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

    private Task WithDatabaseAsync(DatabaseFixture scenario, Action test) =>
        WithDatabaseAsync(async database =>
        {
            await using (scenario)
            {
                scenario.UseDatabase(database);
                test();
            }
        });

    private Task WithDatabaseAsync(Func<IMongoDatabase, Task> test)
    {
        Skip.If(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)),
            $"Set {Variable} to run MongoDB inbox tests against a replica set.");
        // Keep pooled socket I/O on the thread pool across xUnit's per-test execution contexts.
        return Task.Run(async () =>
        {
            var client = fixture.Client;
            var name = $"route66_inbox_test_{Guid.NewGuid():N}";
            var database = client.GetDatabase(name);
            try
            {
                await database.CreateCollectionAsync("orders");
                await test(database);
            }
            finally
            {
                await client.DropDatabaseAsync(name);
            }
        });
    }

    private static async Task DeliverAsync(IServiceProvider provider, string id = "order-1", int orderId = 42, CancellationToken token = default)
    {
        using var incoming = MessageScope.BeginSendingAs(new MessageMetadata(id, "conversation", null));
        await provider.GetRequiredService<ICommandRouter>().SendAsync(new PlaceOrder(orderId), token);
    }

    public sealed record PlaceOrder(int Id) : ICommand;
    public sealed record Placed(int Id) : IEvent;

    public class ReceiptInterceptor : DispatchProxy
    {
        private object _target = null!;
        private Func<ReadConcern, bool>? _hide;
        private Func<Task>? _onDuplicate;

        public static T Wrap<T>(T target, Func<ReadConcern, bool>? hide = null, Func<Task>? onDuplicate = null) where T : class
        {
            var proxy = Create<T, ReceiptInterceptor>();
            var interceptor = (ReceiptInterceptor)(object)proxy;
            interceptor._target = target;
            interceptor._hide = hide;
            interceptor._onDuplicate = onDuplicate;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (_target is IMongoCollection<BsonDocument> collection &&
                targetMethod!.Name == nameof(IMongoCollection<BsonDocument>.FindAsync) &&
                args?[0] is FilterDefinition<BsonDocument> && _hide?.Invoke(collection.Settings.ReadConcern) == true)
            {
                args[0] = Builders<BsonDocument>.Filter.Eq("_id", "absent");
            }

            var result = targetMethod!.Invoke(_target, args);
            if (result is Task insert && targetMethod.Name == nameof(IMongoCollection<BsonDocument>.InsertOneAsync) && _onDuplicate is not null)
            {
                return ObserveInsertAsync(insert, _onDuplicate);
            }

            return result is IMongoCollection<BsonDocument> next ? Wrap(next, _hide, _onDuplicate) : result;
        }

        private static async Task ObserveInsertAsync(Task insert, Func<Task> onDuplicate)
        {
            try
            {
                await insert;
            }
            catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                await onDuplicate();
                throw;
            }
        }
    }

    private sealed class Orders(IMongoDatabase database) : IEventHandler<Placed>
    {
        public IMongoDatabase Database => database;
        public int Attempts { get; set; }
        public Action? AfterPublish { get; set; }
        public List<int> Notifications { get; } = new();

        public ServiceProvider Build(string source = "urn:orders", bool retry = false)
        {
            var services = new ServiceCollection();
            services.AddSingleton(this);
            services.AddSingleton<IEventHandler<Placed>>(this);
            services.AddScoped<ICommandHandler<PlaceOrder>, PlaceHandler>();
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri(source);
                routes.UseDirect(direct =>
                {
                    direct.Send<PlaceOrder>();
                    direct.Publish<Placed>();
                });
                routes.UseInbox(options =>
                {
                    options.For<PlaceOrder>();
                    options.UseMongoDbStore(database, o => o.CollectionName = Receipts).EnsureCreated();

                });
                if (retry)
                {
                    routes.UseRecoverability<PlaceOrder>(options =>
                    {
                        options.InitialDelay = TimeSpan.Zero;
                        options.MaxRetries = 1;
                    });
                }
            });
            return services.BuildServiceProvider(validateScopes: true);
        }

        public Task<List<BsonDocument>> ReadAsync() =>
            database.GetCollection<BsonDocument>("orders").Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();

        public Task<long> ReceiptCountAsync() =>
            database.GetCollection<BsonDocument>(Receipts).CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty);

        public Task HandleAsync(IMessageContext<Placed> context, CancellationToken token)
        {
            Notifications.Add(context.Message.Id);
            return Task.CompletedTask;
        }
    }

    private sealed class PlaceHandler(Orders orders, IMongoDbInboxSession inbox) : ICommandHandler<PlaceOrder>
    {
        public async Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken token)
        {
            inbox.Session.IsInTransaction.ShouldBeTrue();
            var order = new BsonDocument { ["_id"] = context.Message.Id, ["attempt"] = ++orders.Attempts };
            await inbox.Database.GetCollection<BsonDocument>("orders").InsertOneAsync(inbox.Session, order, cancellationToken: token);
            await context.PublishAsync(new Placed(context.Message.Id), token);
            orders.AfterPublish?.Invoke();
        }
    }
}
