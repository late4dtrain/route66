using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox.MongoDb;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Late4dTrain.Route66.Outbox.Tests;

public class MongoDbOutboxTests(MongoDbOutboxTests.ClientFixture fixture) : IClassFixture<MongoDbOutboxTests.ClientFixture>
{
    private const string Variable = "ROUTE66_OUTBOX_MONGODB_CONNECTION_STRING";
    private const string Collection = "outgoing";

    [SkippableFact]
    public Task HandlerFailure_RollsBackTheOrderReceiptAndBatchBeforeRedelivery() => WithDatabaseAsync(async database =>
    {
        var orders = new Orders(database) { FailHandler = true };
        await using var provider = orders.BuildProvider();
        var dispatcher = provider.GetRequiredService<OutboxDispatcher>();

        await Assert.ThrowsAsync<IOException>(() => DeliverAsync(provider));

        Assert.Equal(0, await orders.CountAsync());
        Assert.Empty(orders.Reservations);
        Assert.Empty(orders.Publications);
        Assert.Equal(0, await dispatcher.DrainAsync());
        Assert.Equal(0, await database.GetCollection<BsonDocument>(Collection).CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));

        orders.FailHandler = false;
        await DeliverAsync(provider);
        await DeliverAsync(provider);

        Assert.Equal(2, orders.HandlerCalls);
        Assert.Equal(1, await orders.CountAsync());
        Assert.Equal(1, Assert.Single(orders.Reservations));
        Assert.Single(orders.Publications);
    });

    [SkippableFact]
    public Task Restart_ResumesAtTheFailedMessageWithoutRehandlingOrReplayingThePrefix() => WithDatabaseAsync(async database =>
    {
        var orders = new Orders(database) { FailPublication = true };
        await using (var first = orders.BuildProvider())
        {
            await DeliverAsync(first);
        }

        Assert.Equal(1, await orders.CountAsync());
        Assert.Equal(1, Assert.Single(orders.Reservations));
        var failed = Assert.Single(orders.Publications);
        Assert.NotEqual("order-1", failed.Id);
        Assert.Equal("conversation", failed.Correlation);
        Assert.Equal("order-1", failed.Cause);

        orders.FailPublication = false;
        await using var restarted = orders.BuildProvider();
        var dispatcher = restarted.GetRequiredService<OutboxDispatcher>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await dispatcher.DrainAsync(timeout.Token) == 0)
        {
            await Task.Delay(10, timeout.Token);
        }

        await DeliverAsync(restarted);
        Assert.Equal(1, orders.HandlerCalls);
        Assert.Equal(1, await orders.CountAsync());
        Assert.Single(orders.Reservations);
        Assert.Equal(new[] { failed, failed }, orders.Publications);
        Assert.Equal(0, await dispatcher.DrainAsync());
        Assert.Equal(1, await NewStore(database).PurgeAsync(dispatcher.Owner, TimeSpan.Zero, 10, default));
    });

    [SkippableFact]
    public Task ANewDeliveryWithADuplicateBusinessKey_IsNotMistakenForAHandledMessage() => WithDatabaseAsync(async database =>
    {
        var orders = new Orders(database);
        await using var provider = orders.BuildProvider();
        await DeliverAsync(provider);

        var failure = await Assert.ThrowsAsync<MongoWriteException>(() => DeliverAsync(provider, "different-delivery"));

        Assert.Equal(ServerErrorCategory.DuplicateKey, failure.WriteError.Category);
        Assert.Equal(2, orders.HandlerCalls);
        Assert.Equal(1, await orders.CountAsync());
        Assert.Single(orders.Reservations);
        Assert.Single(orders.Publications);
    });

    [SkippableFact]
    public Task AReclaimedLease_ResumesAtTheSavedPositionAndFencesThePreviousWorker() => WithDatabaseAsync(async database =>
    {
        var store = NewStore(database);
        var other = NewStore(database);
        await store.InitializeAsync(default);
        await other.InitializeAsync(default);
        var lookup = Assert.IsAssignableFrom<ICommittedReceiptLookup>(other);
        Assert.False(await lookup.IsCommittedAsync("orders", "one", default));
        await using (var transaction = await store.BeginAsync("orders", "one", default))
        {
            Assert.NotNull(transaction);
            Assert.False(await lookup.IsCommittedAsync("orders", "one", default));
            await transaction.CommitAsync("batch", default);
        }
        Assert.True(await lookup.IsCommittedAsync("orders", "one", default));
        Assert.False(await lookup.IsCommittedAsync("billing", "one", default));
        Assert.False(await lookup.IsCommittedAsync("orders", "two", default));
        var lease = TimeSpan.FromMinutes(1);
        var first = await store.ClaimAsync("orders", "one", lease, default);
        Assert.NotNull(first);
        Assert.True(await lookup.IsCommittedAsync("orders", "one", default));
        Assert.True(await store.AdvanceAsync(first, 1, false, default));
        Assert.Equal(0, await store.PurgeAsync("orders", TimeSpan.Zero, 10, default));
        await store.DeferAsync(first, TimeSpan.Zero, default);

        var abandoned = await store.ClaimAsync("orders", "one", TimeSpan.FromMilliseconds(1), default);
        Assert.NotNull(abandoned);
        Assert.Equal(1, abandoned.NextIndex);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        OutboxBatch? current;
        while ((current = await other.ClaimAsync("orders", null, lease, timeout.Token)) is null)
        {
            await Task.Delay(10, timeout.Token);
        }

        Assert.Equal("one", current.Id);
        Assert.Equal("batch", current.Payload);
        Assert.Equal(1, current.NextIndex);
        Assert.NotEqual(abandoned.LeaseId, current.LeaseId);
        Assert.False(await store.AdvanceAsync(abandoned, 2, true, default));
        await store.DeferAsync(abandoned, TimeSpan.Zero, default);
        Assert.Null(await store.ClaimAsync("orders", null, lease, default));
        Assert.True(await other.AdvanceAsync(current, 2, true, default));
        Assert.True(await lookup.IsCommittedAsync("orders", "one", default));
        Assert.Null(await store.ClaimAsync("orders", null, lease, default));
        Assert.Equal(1, await store.PurgeAsync("orders", TimeSpan.Zero, 10, default));
        Assert.False(await lookup.IsCommittedAsync("orders", "one", default));
    });

    [SkippableFact]
    public Task Purge_RespectsRetentionPageSizeAndApplicationOwnership() => WithDatabaseAsync(async database =>
    {
        var store = NewStore(database);
        await store.InitializeAsync(default);
        await CommitAsync(store, "orders", "one", null);
        await CommitAsync(store, "orders", "two", null);
        await CommitAsync(store, "billing", "one", null);
        await CommitAsync(store, "orders", "undelivered", "batch");

        Assert.Equal(0, await store.PurgeAsync("orders", TimeSpan.FromDays(1), 10, default));
        Assert.Equal(1, await store.PurgeAsync("orders", TimeSpan.Zero, 1, default));
        Assert.Equal(1, await store.PurgeAsync("orders", TimeSpan.Zero, 10, default));
        Assert.Equal(1, await store.PurgeAsync("billing", TimeSpan.Zero, 10, default));
        Assert.Null(await store.ClaimAsync("billing", null, TimeSpan.FromMinutes(1), default));
        var remaining = await store.ClaimAsync("orders", null, TimeSpan.FromMinutes(1), default);
        Assert.Equal("undelivered", remaining!.Id);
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

    private Task WithDatabaseAsync(Func<IMongoDatabase, Task> test)
    {
        Skip.If(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)), $"Set {Variable} to run MongoDB outbox tests against a replica set.");
        // Keep pooled socket I/O on the thread pool across xUnit's per-test execution contexts.
        return Task.Run(() => RunOnReplicaAsync(test));
    }

    private async Task RunOnReplicaAsync(Func<IMongoDatabase, Task> test)
    {
        var client = fixture.Client;
        var name = $"route66_outbox_test_{Guid.NewGuid():N}";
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
    }

    private static IOutboxStore NewStore(IMongoDatabase database) => new MongoDbOutboxStore(database, Collection);

    private static async Task CommitAsync(IOutboxStore store, string owner, string id, string? payload)
    {
        await using var transaction = await store.BeginAsync(owner, id, default);
        Assert.NotNull(transaction);
        await transaction.CommitAsync(payload, default);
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
                    options.UseMongoDb(database, Collection);
                    options.EnsureCreated = true;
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
            Assert.True(session.Session.IsInTransaction);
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
