using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Late4dTrain.Route66.Outbox.Tests;

public class OutboxRegistrationTests
{
    [Fact]
    public void RequiresOneStoreAndOneRegistration()
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddRoute66(r => r.UseOutbox(_ => { })));
        Assert.Throws<InvalidOperationException>(() => services.AddRoute66(r => r.UseOutbox(o =>
        {
            o.UseInMemoryStore();
            o.UseInMemoryStore();
        })));
        services.AddRoute66(r => r.UseOutbox(o => o.UseInMemoryStore()));
        Assert.Throws<InvalidOperationException>(() => services.AddRoute66(r => r.UseOutbox(o => o.UseInMemoryStore())));
    }

    [Fact]
    public void QueriesCannotBeEnrolled()
    {
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddRoute66(r =>
            r.UseOutbox(o => o.For<Inquiry>())));
    }

    [Theory]
    [InlineData("PollInterval", "00:00:00.0000010")]
    [InlineData("PollInterval", "50.00:00:00")]
    [InlineData("LeaseDuration", "00:00:00")]
    [InlineData("RetryDelay", "-00:00:01")]
    [InlineData("Retention", "00:00:00")]
    [InlineData("BatchSize", "0")]
    public void InvalidSettingsFailAtRegistration(string key, string value)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Outbox:" + key] = value
        }).Build();
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection()
            .AddRoute66(config, routes => routes.UseOutbox(o => o.UseInMemoryStore())));
        Assert.Equal(key, error.ParamName);
    }

    [Fact]
    public async Task ConfigurationAppliesBeforeCodeAndRegisteringWithoutAHostRequiresNoDatabase()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Outbox:PollInterval"] = "00:00:12",
            ["Outbox:BatchSize"] = "20",
            ["Outbox:EnsureCreated"] = "true"
        }).Build();
        var services = new ServiceCollection();
        services.AddRoute66(configuration, r => r.UseOutbox(o =>
        {
            o.UsePostgreSql(() => throw new InvalidOperationException("Unexpected connection"));
            o.BatchSize = 5;
        }));
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var settings = provider.GetRequiredService<OutboxSettings>();
        Assert.Equal(TimeSpan.FromSeconds(12), settings.PollInterval);
        Assert.Equal(5, settings.BatchSize);
        Assert.True(settings.EnsureCreated);
        await using var scope = provider.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<IOutboxSession>();
        Assert.Throws<InvalidOperationException>(() => session.Transaction);
    }

    [Fact]
    public async Task WorkerRecoversOnlyItsOwnBatchesAfterRestartAndPreservesTheOriginalMessageId()
    {
        var clock = new TestClock();
        var store = new InMemoryOutboxStore(clock);
        var first = new Probe { Fail = true };
        await using (var app = Build(store, first))
        {
            await app.GetRequiredService<ICommandRouter>().SendAsync(new Submit());
            Assert.Single(first.Sent);
        }

        clock.Advance();
        await using var other = Build(store, new Probe(), "urn:unrelated");
        Assert.Equal(0, await other.GetRequiredService<OutboxDispatcher>().DrainAsync());
        var next = new Probe();
        await using var replica = Build(store, next);
        var worker = replica.GetServices<IHostedService>().OfType<OutboxWorker>().Single();
        await worker.StartAsync(default);
        try
        {
            await next.Delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await worker.StopAsync(default);
        }

        Assert.Equal(first.Sent, next.Sent);
        Assert.Equal(0, next.Calls);
    }

    [Fact]
    public async Task ACorruptBatchIsDeferredWithoutBlockingValidMessagesOrLoadingUnregisteredTypes()
    {
        var clock = new TestClock();
        var store = new InMemoryOutboxStore(clock);
        var probe = new Probe { Fail = true };
        await using var app = Build(store, probe);
        var dispatcher = app.GetRequiredService<OutboxDispatcher>();
        await using (var bad = await store.BeginAsync(dispatcher.Owner, "broken", default))
        {
            await bad!.CommitAsync("not json", default);
        }

        await app.GetRequiredService<ICommandRouter>().SendAsync(new Submit());
        clock.Advance();
        probe.Fail = false;
        Assert.Equal(2, await dispatcher.DrainAsync());
        Assert.Equal(0, await dispatcher.DrainAsync());
        Assert.Equal(2, probe.Sent.Count);
        Assert.Equal(probe.Sent[0], probe.Sent[1]);
        clock.Advance();
        Assert.Equal(1, await dispatcher.DrainAsync());
    }

    [Fact]
    public async Task CancellationAfterCommitLeavesTheBatchForRecoveryWithoutReplayingTheHandler()
    {
        var clock = new TestClock();
        var store = new InMemoryOutboxStore(clock);
        using var cancel = new CancellationTokenSource();
        var probe = new Probe { Cancel = cancel };
        await using var app = Build(store, probe);
        var router = app.GetRequiredService<ICommandRouter>();
        using var identity = MessageScope.BeginSendingAs(new MessageMetadata("one", "tracking", null));
        await router.SendAsync(new Submit(), cancel.Token);
        Assert.True(cancel.IsCancellationRequested);
        Assert.Single(probe.Sent);
        probe.Cancel = null;
        clock.Advance();
        Assert.Equal(1, await app.GetRequiredService<OutboxDispatcher>().DrainAsync());
        await router.SendAsync(new Submit());
        Assert.Equal(1, probe.Calls);
        Assert.Equal(2, probe.Sent.Count);
        Assert.Equal(probe.Sent[0], probe.Sent[1]);
    }

    private static ServiceProvider Build(IOutboxStore store, Probe probe, string source = "urn:orders")
    {
        var services = new ServiceCollection();
        services.AddSingleton<ICommandHandler<Submit>>(probe);
        services.AddSingleton<IEventHandler<Submitted>>(probe);
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri(source);
            routes.UseOutbox(options =>
            {
                options.UseStore(store);
                options.For<Submit>();
            });
            routes.UseDirect(direct =>
            {
                direct.Send<Submit>();
                direct.Publish<Submitted>();
            });
        });
        return services.BuildServiceProvider(validateScopes: true);
    }

    public sealed record Submit : ICommand;
    public sealed record Submitted : IEvent;
    public sealed record Inquiry : IQuery<int>;

    private sealed class Probe : ICommandHandler<Submit>, IEventHandler<Submitted>
    {
        public List<string> Sent { get; } = new();
        public TaskCompletionSource Delivered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Fail { get; set; }
        public int Calls { get; private set; }
        public CancellationTokenSource? Cancel { get; set; }

        public Task HandleAsync(IMessageContext<Submit> context, CancellationToken token)
        {
            Calls++;
            return context.PublishAsync(new Submitted(), token);
        }

        public Task HandleAsync(IMessageContext<Submitted> context, CancellationToken token)
        {
            Sent.Add(context.MessageId);
            Cancel?.Cancel();
            token.ThrowIfCancellationRequested();
            if (Fail)
            {
                throw new IOException("Broker unavailable.");
            }

            Delivered.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance() => _now += TimeSpan.FromHours(1);
    }
}
