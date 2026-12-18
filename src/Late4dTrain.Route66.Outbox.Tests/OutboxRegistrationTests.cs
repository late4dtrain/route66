using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Outbox.Tests;

public class OutboxRegistrationTests
{
    [Theory]
    [AutoData]
    public void RequiresOneStoreAndOneRegistration(RegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenAMissingAndADuplicateStore())
            .When(_ => fixture.WhenRegisteringAValidOutboxTwice())
            .Then(_ => fixture.ThenOnlyTheFirstValidRegistrationSucceeds())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void QueriesCannotBeEnrolled(RegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenAQuery())
            .When(_ => fixture.WhenEnrollingItInTheOutbox())
            .Then(_ => fixture.ThenRegistrationIsRejected())
            .BDDfy();
    }

    [Theory]
    [InlineData("PollInterval", "00:00:00.0000010")]
    [InlineData("PollInterval", "50.00:00:00")]
    [InlineData("LeaseDuration", "00:00:00")]
    [InlineData("DeliveryTimeout", "00:00:00")]
    [InlineData("DeliveryTimeout", "55.00:00:00")]
    [InlineData("RetryDelay", "-00:00:01")]
    [InlineData("Retention", "00:00:00")]
    [InlineData("BatchSize", "0")]
    [InlineData("MaxDeliveryAttempts", "0")]
    [InlineData("MaxDeliveryAge", "00:00:00")]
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuarantineBudgetsRequireAnExplicitSourceAndSupportConfiguration(bool configured)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Outbox:MaxDeliveryAttempts"] = "3",
            ["Outbox:DeliveryTimeout"] = "00:04:00",
            ["Outbox:MaxDeliveryAge"] = "02:00:00"
        }).Build();
        void Register() => services.AddRoute66(config, routes =>
        {
            if (configured)
            {
                routes.Source = new Uri("urn:orders");
            }
            routes.UseOutbox(options => options.UseInMemoryStore());
        });
        if (!configured)
        {
            Assert.Throws<InvalidOperationException>(Register);
            return;
        }
        Register();
        await using var provider = services.BuildServiceProvider();
        var settings = provider.GetRequiredService<OutboxSettings>();
        settings.MaxDeliveryAttempts.ShouldBe(3);
        settings.DeliveryTimeout.ShouldBe(TimeSpan.FromMinutes(4));
        settings.MaxDeliveryAge.ShouldBe(TimeSpan.FromHours(2));
        provider.GetRequiredService<OutboxRecovery>().ShouldNotBeNull();
    }

    [Theory]
    [AutoData]
    public void ConfigurationAppliesBeforeCodeAndRegisteringWithoutAHostRequiresNoDatabase(RegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenOutboxConfiguration())
            .When(_ => fixture.WhenCodeOverridesTheBatchSize())
            .Then(_ => fixture.ThenSettingsAreAvailableWithoutADatabaseOrHost())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task WorkerRecoversOnlyItsOwnBatchesAfterRestartAndPreservesTheOriginalMessageId(RecoveryFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAFailedPublicationBeforeShutdown())
                .When(_ => fixture.WhenADifferentOwnerAndAReplicaRestart())
                .Then(_ => fixture.ThenOnlyTheReplicaDeliversTheOriginalMessage())
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task ACorruptBatchIsDeferredWithoutBlockingValidMessagesOrLoadingUnregisteredTypes(
        bool missingCreationTime, RecoveryFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenACorruptBatchAndAFailedPublication(missingCreationTime))
                .When(_ => fixture.WhenDrainingAfterTheTransportRecovers())
                .Then(_ => fixture.ThenOnlyTheCorruptBatchNeedsAnotherRetry())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task AScheduledRowWithMultipleMessagesIsDeferredBeforeEitherIsPublished(RecoveryFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAScheduleWithTwoMessages())
                .When(_ => fixture.WhenDrainingAfterTheTransportRecovers())
                .Then(_ => fixture.ThenTheWholeScheduleRemainsPending())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task CancellationAfterCommitLeavesTheBatchForRecoveryWithoutReplayingTheHandler(RecoveryFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenCancellationDuringPublication())
                .When(_ => fixture.WhenTheCommandIsCommittedAndRedelivered())
                .Then(_ => fixture.ThenOnlyThePublicationIsRetried())
                .BDDfy();
        }
    }

    public sealed class RegistrationFixture
    {
        private readonly ServiceCollection _services = new();
        private IConfiguration _configuration = null!;
        private Action<Route66OutboxOptions> _enroll = null!;
        private Exception? _missingStore;
        private Exception? _duplicateStore;
        private Exception? _registrationError;

        public void GivenAMissingAndADuplicateStore()
        {
            _missingStore = Record.Exception(() => _services.AddRoute66(r => r.UseOutbox(_ => { })));
            _duplicateStore = Record.Exception(() => _services.AddRoute66(r => r.UseOutbox(o =>
            {
                o.UseInMemoryStore();
                o.UseInMemoryStore();
            })));
        }

        public void WhenRegisteringAValidOutboxTwice()
        {
            _services.AddRoute66(r => r.UseOutbox(o => o.UseInMemoryStore()));
            _registrationError = Record.Exception(() => _services.AddRoute66(r => r.UseOutbox(o => o.UseInMemoryStore())));
        }

        public void ThenOnlyTheFirstValidRegistrationSucceeds()
        {
            _missingStore.ShouldBeOfType<InvalidOperationException>();
            _duplicateStore.ShouldBeOfType<InvalidOperationException>();
            _registrationError.ShouldBeOfType<InvalidOperationException>();
        }

        public void GivenAQuery() => _enroll = o => o.For<Inquiry>();

        public void WhenEnrollingItInTheOutbox() =>
            _registrationError = Record.Exception(() => _services.AddRoute66(r => r.UseOutbox(_enroll)));

        public void ThenRegistrationIsRejected() => _registrationError.ShouldBeOfType<ArgumentException>();

        public void GivenOutboxConfiguration() =>
            _configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Outbox:PollInterval"] = "00:00:12",
                ["Outbox:BatchSize"] = "20"
            }).Build();

        public void WhenCodeOverridesTheBatchSize() => _services.AddRoute66(_configuration, r => r.UseOutbox(o =>
        {
            o.UsePostgreSqlStore(() => throw new InvalidOperationException("Unexpected connection")).EnsureCreated();
            o.BatchSize = 5;
        }));

        public async Task ThenSettingsAreAvailableWithoutADatabaseOrHost()
        {
            await using var provider = _services.BuildServiceProvider(validateScopes: true);
            var settings = provider.GetRequiredService<OutboxSettings>();
            settings.PollInterval.ShouldBe(TimeSpan.FromSeconds(12));
            settings.BatchSize.ShouldBe(5);
            settings.EnsureCreated.ShouldBeTrue();
            await using var scope = provider.CreateAsyncScope();
            var session = scope.ServiceProvider.GetRequiredService<IOutboxSession>();
            Record.Exception(() => session.Connection).ShouldBeOfType<InvalidOperationException>()
                .Message.ShouldStartWith("No active IOutboxSession.", Case.Sensitive);
            Record.Exception(() => session.Transaction).ShouldBeOfType<InvalidOperationException>()
                .Message.ShouldStartWith("No active IOutboxSession.", Case.Sensitive);
        }
    }

    public sealed class RecoveryFixture : IAsyncDisposable
    {
        private readonly TestClock _clock = new();
        private readonly InMemoryOutboxStore _store;
        private readonly Probe _probe = new();
        private readonly Probe _replica = new();
        private readonly CancellationTokenSource _cancellation = new();
        private ServiceProvider? _app;
        private int _drained;

        public RecoveryFixture() => _store = new InMemoryOutboxStore(_clock);

        public async Task GivenAFailedPublicationBeforeShutdown()
        {
            _probe.Fail = true;
            await using var app = Build(_store, _probe);
            await app.GetRequiredService<ICommandRouter>().SendAsync(new Submit());
            _probe.Sent.ShouldHaveSingleItem();
        }

        public async Task WhenADifferentOwnerAndAReplicaRestart()
        {
            _clock.Advance();
            await using var other = Build(_store, new Probe(), "urn:unrelated");
            _drained = await other.GetRequiredService<OutboxDispatcher>().DrainAsync();
            _app = Build(_store, _replica);
            var worker = _app.GetServices<IHostedService>().OfType<OutboxWorker>().Single();
            await worker.StartAsync(default);
            try
            {
                await _replica.Delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                await worker.StopAsync(default);
            }
        }

        public void ThenOnlyTheReplicaDeliversTheOriginalMessage()
        {
            _app!.GetServices<IWorkerProbe>().Single(p => p.Kind == "outbox").Read().Attempts.ShouldBe(1);
            _drained.ShouldBe(0);
            _replica.Sent.ShouldBe(_probe.Sent);
            _replica.Calls.ShouldBe(0);
        }

        public async Task GivenACorruptBatchAndAFailedPublication(bool missingCreationTime)
        {
            _probe.Fail = true;
            _app = Build(_store, _probe);
            var dispatcher = _app.GetRequiredService<OutboxDispatcher>();
            await using (var bad = await _store.BeginAsync(dispatcher.Owner, "broken", default))
            {
                var payload = missingCreationTime
                    ? JsonSerializer.Serialize(new[]
                    {
                        new
                        {
                            Kind = "event",
                            Contract = new MessageTypeNames().Get(typeof(Submitted)),
                            Id = "missing-creation",
                            CorrelationId = "conversation",
                            Data = new Submitted()
                        }
                    })
                    : "not json";
                await bad!.CommitAsync(payload, null, [], default);
            }

            await _app.GetRequiredService<ICommandRouter>().SendAsync(new Submit());
        }

        public async Task GivenAScheduleWithTwoMessages()
        {
            _app = Build(_store, _probe);
            var dispatcher = _app.GetRequiredService<OutboxDispatcher>();
            var payload = JsonSerializer.Serialize(new[] { "first", "second" }.Select(id => new StoredMessage
            {
                Kind = "event",
                Contract = dispatcher.TypeNames.Get(typeof(Submitted)),
                Id = id,
                CreatedAt = _clock.GetUtcNow(),
                CorrelationId = "conversation",
                Data = JsonSerializer.SerializeToElement(new Submitted())
            }));
            await using var transaction = await _store.BeginAsync(dispatcher.Owner, "parent", default);
            await transaction!.CommitAsync(null, null, [new OutboxSchedule("child", payload, _clock.GetUtcNow())], default);
        }

        public async Task ThenTheWholeScheduleRemainsPending()
        {
            _drained.ShouldBe(1);
            _probe.Sent.ShouldBeEmpty();
            _clock.Advance();
            var dispatcher = _app!.GetRequiredService<OutboxDispatcher>();
            var child = await _store.ClaimAsync(dispatcher.Owner, "child", TimeSpan.FromMinutes(1), default);
            child.ShouldNotBeNull().NextIndex.ShouldBe(0);
        }

        public async Task WhenDrainingAfterTheTransportRecovers()
        {
            _clock.Advance();
            _probe.Fail = false;
            _drained = await _app!.GetRequiredService<OutboxDispatcher>().DrainAsync();
        }

        public async Task ThenOnlyTheCorruptBatchNeedsAnotherRetry()
        {
            var dispatcher = _app!.GetRequiredService<OutboxDispatcher>();
            _drained.ShouldBe(2);
            (await dispatcher.DrainAsync()).ShouldBe(0);
            _probe.Sent.Count.ShouldBe(2);
            _probe.Sent[1].ShouldBe(_probe.Sent[0]);
            _clock.Advance();
            (await dispatcher.DrainAsync()).ShouldBe(1);
        }

        public void GivenCancellationDuringPublication()
        {
            _probe.Cancel = _cancellation;
            _app = Build(_store, _probe);
        }

        public async Task WhenTheCommandIsCommittedAndRedelivered()
        {
            var router = _app!.GetRequiredService<ICommandRouter>();
            using var identity = MessageScope.BeginSendingAs(new MessageMetadata("one", "tracking", null));
            await router.SendAsync(new Submit(), _cancellation.Token);
            _cancellation.IsCancellationRequested.ShouldBeTrue();
            _probe.Sent.ShouldHaveSingleItem();
            _probe.Cancel = null;
            _clock.Advance();
            _drained = await _app!.GetRequiredService<OutboxDispatcher>().DrainAsync();
            await router.SendAsync(new Submit());
        }

        public void ThenOnlyThePublicationIsRetried()
        {
            _drained.ShouldBe(1);
            _probe.Calls.ShouldBe(1);
            _probe.Sent.Count.ShouldBe(2);
            _probe.Sent[1].ShouldBe(_probe.Sent[0]);
        }

        public async ValueTask DisposeAsync()
        {
            _cancellation.Dispose();
            if (_app is not null)
            {
                await _app.DisposeAsync();
            }
        }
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
