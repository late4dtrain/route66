using System.Reflection;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Inbox.MongoDb;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Late4dTrain.Route66.Inbox.Tests;

public class MongoDbInboxTests(MongoDbInboxTests.ClientFixture fixture) : IClassFixture<MongoDbInboxTests.ClientFixture>
{
    private const string Variable = "ROUTE66_INBOX_MONGODB_CONNECTION_STRING";
    private const string Receipts = "incoming";

    [SkippableFact]
    public Task FailedHandler_RollsBackTheOrderAndReceiptButLeavesInlineNotificationsVisible() => WithDatabaseAsync(async orders =>
    {
        await using var provider = orders.Build();
        orders.AfterPublish = () => throw new IOException("Rollback requested");

        await Assert.ThrowsAsync<IOException>(() => DeliverAsync(provider));

        Assert.Empty(await orders.ReadAsync());
        Assert.Equal(0, await orders.ReceiptCountAsync());
        Assert.Equal(42, Assert.Single(orders.Notifications));

        orders.AfterPublish = null;
        await DeliverAsync(provider);
        await DeliverAsync(provider);
        Assert.Equal(2, orders.Attempts);
        Assert.Equal(2, Assert.Single(await orders.ReadAsync())["attempt"].AsInt32);
        Assert.Equal(1, await orders.ReceiptCountAsync());
        Assert.Equal(new[] { 42, 42 }, orders.Notifications);
    });

    [SkippableFact]
    public Task CancellationAfterTheInsert_AbortsTheTransactionEvenWhenTheHandlerReturns() => WithDatabaseAsync(async orders =>
    {
        await using var provider = orders.Build(retry: true);
        using var stopping = new CancellationTokenSource();
        orders.AfterPublish = stopping.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DeliverAsync(provider, token: stopping.Token));

        Assert.Equal(1, orders.Attempts);
        Assert.Empty(await orders.ReadAsync());
        Assert.Equal(0, await orders.ReceiptCountAsync());
        orders.AfterPublish = null;
        await DeliverAsync(provider);
        Assert.Equal(2, Assert.Single(await orders.ReadAsync())["attempt"].AsInt32);
        Assert.Equal(1, await orders.ReceiptCountAsync());
    });

    [SkippableFact]
    public Task LocalRetry_EnlistsTheNewAttemptAndCommitsOnlyItsWrite() => WithDatabaseAsync(async orders =>
    {
        await using var provider = orders.Build(retry: true);
        orders.AfterPublish = () =>
        {
            if (orders.Attempts == 1)
            {
                throw new IOException("Retry this delivery");
            }
        };

        await DeliverAsync(provider);
        await DeliverAsync(provider);

        Assert.Equal(2, orders.Attempts);
        Assert.Equal(2, Assert.Single(await orders.ReadAsync())["attempt"].AsInt32);
        Assert.Equal(1, await orders.ReceiptCountAsync());
        Assert.Equal(new[] { 42, 42 }, orders.Notifications);
    });

    [SkippableFact]
    public Task AReceipt_SurvivesRestartAndIsScopedToTheReceivingApplication() => WithDatabaseAsync(async orders =>
    {
        await using (var first = orders.Build())
        {
            await DeliverAsync(first);
        }

        await using var restarted = orders.Build();
        await DeliverAsync(restarted);
        Assert.Equal(1, orders.Attempts);
        Assert.Equal(42, Assert.Single(await orders.ReadAsync())["_id"].AsInt32);

        await using var other = orders.Build(source: "urn:billing");
        await DeliverAsync(other, orderId: 43);
        await DeliverAsync(other, orderId: 43);
        Assert.Equal(2, orders.Attempts);
        Assert.Equal(new[] { 42, 43 }, orders.Notifications);
        Assert.Equal(2, await orders.ReceiptCountAsync());
    });

    [SkippableFact]
    public Task AnUnrelatedUniqueKeyFailure_IsNotMistakenForAnInboxDuplicate() => WithDatabaseAsync(async orders =>
    {
        await using var provider = orders.Build();
        await DeliverAsync(provider);

        var error = await Assert.ThrowsAsync<MongoWriteException>(() => DeliverAsync(provider, id: "order-2"));

        Assert.Equal(ServerErrorCategory.DuplicateKey, error.WriteError.Category);
        Assert.Equal(1, await orders.ReceiptCountAsync());
        Assert.Single(await orders.ReadAsync());
        await DeliverAsync(provider, id: "order-2", orderId: 43);
        Assert.Equal(new[] { 42, 43 }, orders.Notifications);
        Assert.Equal(2, await orders.ReceiptCountAsync());
    });

    [SkippableFact]
    public Task PurgingTheConflictingReceiptBeforeVerification_AllowsAFreshReservation() => WithDatabaseAsync(async orders =>
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var store = new MongoDbInboxStore(orders.Database, Receipts);
        await store.InitializeAsync(token);
        await using (var first = await store.BeginAsync("owner", "same", token))
        {
            Assert.NotNull(first);
            await first.CommitAsync(token);
        }

        // The real insert loses to the existing _id. Run cleanup before the
        // store can check whether the conflicting receipt is still present.
        var purged = 0;
        var database = ReceiptInterceptor.Wrap(orders.Database, onDuplicate: async () =>
        {
            purged += await store.PurgeAsync("owner", TimeSpan.Zero, 1, token);
        });
        var replica = new MongoDbInboxStore(database, Receipts);
        await using (var fresh = await replica.BeginAsync("owner", "same", token))
        {
            Assert.Equal(1, purged);
            Assert.NotNull(fresh);
            await fresh.CommitAsync(token);
        }

        Assert.Null(await store.BeginAsync("owner", "same", token));
        Assert.Equal(1, await orders.ReceiptCountAsync());
    });

    [SkippableFact]
    public Task AUniqueIndexOnTheInboxItself_DoesNotStartWaitingForAnUnrelatedKey() => WithDatabaseAsync(async orders =>
    {
        var store = new MongoDbInboxStore(orders.Database, Receipts);
        await store.InitializeAsync(default);
        await orders.Database.GetCollection<BsonDocument>(Receipts).Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("_id.owner"),
                new CreateIndexOptions { Unique = true }));
        await using (var first = await store.BeginAsync("owner", "first", default))
        {
            Assert.NotNull(first);
            await first.CommitAsync(default);
        }

        var conflicts = 0;
        var database = ReceiptInterceptor.Wrap(orders.Database, onDuplicate: () =>
        {
            conflicts++;
            return Task.CompletedTask;
        });
        var replica = new MongoDbInboxStore(database, Receipts);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var error = await Assert.ThrowsAsync<MongoWriteException>(() => replica.BeginAsync("owner", "other", timeout.Token));
        Assert.Equal(ServerErrorCategory.DuplicateKey, error.WriteError.Category);
        Assert.Equal(1, conflicts);
        Assert.Equal(1, await orders.ReceiptCountAsync());
    });

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ALocallyVisibleReceipt_RequiresMajorityConfirmationOrCancellation(bool cancel) => WithDatabaseAsync(async orders =>
    {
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
    public Task ConcurrentReservation_RequiresProofOfCommitBeforeSkipping(bool commit) => WithDatabaseAsync(async orders =>
    {
        await using var provider = orders.Build();
        await using var replica = orders.Build();
        var firstStore = provider.GetRequiredService<IInboxStore>();
        var secondStore = replica.GetRequiredService<IInboxStore>();
        var owner = provider.GetRequiredService<InboxMaintenance>().Owner;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        await firstStore.InitializeAsync(token);
        var lookup = Assert.IsAssignableFrom<ICommittedReceiptLookup>(secondStore);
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

    [SkippableFact]
    public Task Purge_RespectsRetentionBatchSizeAndApplicationOwnership() => WithDatabaseAsync(async orders =>
    {
        await using var provider = orders.Build();
        await using var other = orders.Build(source: "urn:billing");
        await DeliverAsync(provider);
        await DeliverAsync(provider, id: "order-2", orderId: 43);
        await DeliverAsync(other, orderId: 44);

        var owner = provider.GetRequiredService<InboxMaintenance>().Owner;
        var store = provider.GetRequiredService<IInboxStore>();
        Assert.Equal(0, await store.PurgeAsync(owner, TimeSpan.FromHours(1), 10, default));
        Assert.Equal(1, await store.PurgeAsync(owner, TimeSpan.Zero, 1, default));
        Assert.Equal(1, await store.PurgeAsync(owner, TimeSpan.Zero, 10, default));
        Assert.Equal(0, await store.PurgeAsync(owner, TimeSpan.Zero, 10, default));
        Assert.Equal(1, await orders.ReceiptCountAsync());

        await DeliverAsync(other, orderId: 44);
        await DeliverAsync(provider, orderId: 45);
        Assert.Equal(new[] { 42, 43, 44, 45 }, orders.Notifications);
    });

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

    private Task WithDatabaseAsync(Func<Orders, Task> test)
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
                await test(new Orders(database));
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
                    options.UseMongoDb(database, Receipts);
                    options.EnsureCreated = true;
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
            Assert.True(inbox.Session.IsInTransaction);
            var order = new BsonDocument { ["_id"] = context.Message.Id, ["attempt"] = ++orders.Attempts };
            await inbox.Database.GetCollection<BsonDocument>("orders").InsertOneAsync(inbox.Session, order, cancellationToken: token);
            await context.PublishAsync(new Placed(context.Message.Id), token);
            orders.AfterPublish?.Invoke();
        }
    }
}
