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
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Outbox.Tests;

public class DurableScheduleTests
{
    [Theory]
    [AutoData]
    public async Task AHandlerThatOnlySchedulesWorkKeepsItsReceiptUntilTheLastChildIsDone(Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAnEnrolledHandler())
                .When(_ => scenario.WhenARolledBackDeliveryIsRetried())
                .Then(_ => scenario.ThenOnlyTheCommittedScheduleSurvivesAndProtectsTheHandler())
                .And(_ => scenario.AndLateDeliveryHasTheOriginalCauseAndRecordsLateness())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task ThrowingLatenessListenerCannotPreventScheduledDelivery(Scenario scenario)
    {
        await using (scenario)
        {
            scenario.GivenAnEnrolledHandler();
            using var listener = new Testing.ThrowingMeterListener(scenario.Metrics, "route66.outbox.schedule.lateness");
            await scenario.WhenARolledBackDeliveryIsRetried();
            await scenario.ThenOnlyTheCommittedScheduleSurvivesAndProtectsTheHandler();
            await scenario.AndLateDeliveryHasTheOriginalCauseAndRecordsLateness(checkMetric: false);
            listener.ThenTheListenerRan();
        }
    }

    [Theory]
    [AutoData]
    public async Task AFailedAttemptNeverReopensTheCancellationWindow(Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAnEnrolledHandler())
                .When(_ => scenario.WhenSchedulingAcrossTwoOwners())
                .Then(_ => scenario.ThenTheOriginalDeadlineAndSnapshotSurviveLeaseLoss())
                .And(_ => scenario.AndAfterDeferralCancellationStillFails())
                .BDDfy();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProducersRequireAnExplicitSourceEvenWhenAnotherRegistrationClearsIt(bool clear)
    {
        var services = new ServiceCollection();
        void Register() => services.AddRoute66(routes =>
        {
            routes.UseOutbox(options =>
            {
                options.ProducerOnly = true;
                options.UseInMemoryStore();
            });
            if (clear)
            {
                routes.Source = new Uri("urn:test");
            }
        });

        if (clear)
        {
            Register();
            Assert.Throws<InvalidOperationException>(() => services.AddRoute66(routes => routes.Source = null));
        }
        else
        {
            Assert.Throws<InvalidOperationException>(Register);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProducerOnlyAndHandlerFiltersAreMutuallyExclusive(bool configured)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Outbox:ProducerOnly"] = configured.ToString()
        }).Build();
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddRoute66(config, routes =>
        {
            routes.Source = new Uri("urn:test");
            routes.UseOutbox(options =>
            {
                if (!configured)
                {
                    options.ProducerOnly = true;
                }
                options.For<Submit>();
                options.UseInMemoryStore();
            });
        }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AmbiguousWireNamesFailBeforeTheBusinessOperationCommits(bool scheduled)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:test");
            routes.UseDirect(direct =>
            {
                direct.Publish<Due>();
                direct.Publish<Collision>();
            });
            routes.UseOutbox(options =>
            {
                options.ProducerOnly = true;
                options.UseInMemoryStore();
            });
        });
        await using var provider = services.BuildServiceProvider();
        var producer = provider.GetRequiredService<IProducerOutbox>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => producer.ExecuteAsync("submit", "request", async (writer, token) =>
        {
            if (scheduled)
            {
                await writer.SchedulePublishAsync(new Due(), TimeSpan.Zero, token);
            }
            else
            {
                await writer.PublishAsync(new Due(), token);
            }
        }));
        (await producer.FindAsync("submit", "request")).ShouldBeNull();
    }

    public sealed record Submit : ICommand;
    [MessageType("due")]
    public sealed record Due : IEvent;
    [MessageType("due")]
    public sealed record Collision : IEvent;

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch.AddDays(1);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(int seconds) => _now = _now.AddSeconds(seconds);
    }

    public sealed class Scenario : IAsyncDisposable, IEventHandler<Due>
    {
        private readonly Clock _clock = new();
        private const string Source = "urn:billing";
        private InMemoryOutboxStore _store = null!;
        private ServiceProvider _services = null!;
        private IOutboxScheduler _late = null!;
        private int _attempts;
        private string? _cause;
        private int _events;
        private OutboxScheduleHandle _handle = null!;
        private OutboxBatch _leased = null!;
        private MetricCollector<double> _lateness = null!;
        private IProducerOutbox Producer => _services.GetRequiredService<IProducerOutbox>();
        private OutboxDispatcher Dispatcher => _services.GetRequiredService<OutboxDispatcher>();
        public Route66Metrics Metrics => _services.GetRequiredService<Route66Metrics>();

        public void GivenAnEnrolledHandler()
        {
            _store = new InMemoryOutboxStore(_clock);
            _services = Build(Source);
            _lateness = new MetricCollector<double>(_services.GetRequiredService<Route66Metrics>().Meter, "route66.outbox.schedule.lateness");
        }

        private ServiceProvider Build(string source)
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton<IEventHandler<Due>>(this);
            services.AddScoped<ICommandHandler<Submit>>(p => new Handler(this, p.GetRequiredService<IOutboxScheduler>()));
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri(source);
                routes.UseDirect(direct =>
                {
                    direct.Send<Submit>();
                    direct.Publish<Due>();
                });
                routes.UseOutbox(options =>
                {
                    options.EnableProducers = true;
                    options.For<Submit>();
                    options.UseStore(_store);
                    options.Retention = TimeSpan.FromSeconds(1);
                });
            });
            return services.BuildServiceProvider(validateScopes: true);
        }

        private sealed class Handler(Scenario scenario, IOutboxScheduler scheduler) : ICommandHandler<Submit>
        {
            public async Task HandleAsync(IMessageContext<Submit> context, CancellationToken token)
            {
                scenario._late = scheduler;
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    scenario.Producer.ExecuteAsync("nested", "request", (_, _) => Task.CompletedTask, token));
                await scheduler.SchedulePublishAsync(new Due(), TimeSpan.FromSeconds(10), token);
                if (++scenario._attempts == 1)
                {
                    throw new IOException("roll back");
                }
            }
        }

        private async Task DeliverAsync()
        {
            using var sending = MessageScope.BeginSendingAs(new MessageMetadata("original", "conversation", null));
            await _services.GetRequiredService<ICommandRouter>().SendAsync(new Submit());
        }

        public async Task WhenARolledBackDeliveryIsRetried()
        {
            await Assert.ThrowsAsync<IOException>(DeliverAsync);
            await DeliverAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => _late.SchedulePublishAsync(new Due(), TimeSpan.Zero));
        }

        public async Task ThenOnlyTheCommittedScheduleSurvivesAndProtectsTheHandler()
        {
            _clock.Advance(9);
            (await Dispatcher.DrainAsync()).ShouldBe(0);
            await DeliverAsync();
            _attempts.ShouldBe(2);
            _events.ShouldBe(0);
        }

        public Task AndLateDeliveryHasTheOriginalCauseAndRecordsLateness() =>
            AndLateDeliveryHasTheOriginalCauseAndRecordsLateness(checkMetric: true);

        public async Task AndLateDeliveryHasTheOriginalCauseAndRecordsLateness(bool checkMetric)
        {
            _clock.Advance(4);
            (await Dispatcher.DrainAsync()).ShouldBe(1);
            _events.ShouldBe(1);
            _cause.ShouldBe("original");
            if (checkMetric) _lateness.GetMeasurementSnapshot().ShouldHaveSingleItem().Value.ShouldBe(3d);
            await DeliverAsync();
            _attempts.ShouldBe(2);
            _clock.Advance(2);
            await Dispatcher.DrainAsync();
            await DeliverAsync();
            _attempts.ShouldBe(3);
        }

        public async Task WhenSchedulingAcrossTwoOwners()
        {
            await using var other = Build("urn:warehouse");
            var result = await Producer.ExecuteAsync("submit", "v1", async (writer, token) =>
            {
                _handle = await writer.SchedulePublishAsync(new Due(), TimeSpan.FromSeconds(10), token, DateTimeOffset.UnixEpoch);
            });
            result.Schedules.Single().ShouldBe(_handle);
            (await other.GetRequiredService<IProducerOutbox>().CancelAsync(_handle)).ShouldBeFalse();
            _clock.Advance(10);
            (await other.GetRequiredService<OutboxDispatcher>().DrainAsync()).ShouldBe(0);
        }

        public async Task ThenTheOriginalDeadlineAndSnapshotSurviveLeaseLoss()
        {
            var owner = DeliveryIdentity.ConsumerKey(Source);
            var first = (await _store.ClaimAsync(owner, null, TimeSpan.FromSeconds(1), default)).ShouldNotBeNull();
            var message = JsonSerializer.Deserialize<StoredMessage[]>(first.Payload)!.Single();
            message.CreatedAt.ShouldBe(_clock.GetUtcNow().AddSeconds(-10));
            message.OccurredAt.ShouldBe(DateTimeOffset.UnixEpoch);
            first.DueAt.ShouldBe(_clock.GetUtcNow());
            _clock.Advance(1);
            (await _store.AdvanceAsync(first, 1, true, default)).ShouldBeFalse();
            _leased = (await _store.ClaimAsync(owner, null, TimeSpan.FromSeconds(5), default)).ShouldNotBeNull();
            _leased.Payload.ShouldBe(first.Payload);
            _leased.DueAt.ShouldBe(first.DueAt);
        }

        public async Task AndAfterDeferralCancellationStillFails()
        {
            await _store.DeferAsync(_leased, TimeSpan.FromSeconds(2), default);
            (await Producer.CancelAsync(_handle)).ShouldBeFalse();
            (await Dispatcher.DrainAsync()).ShouldBe(0);
            _clock.Advance(2);
            (await Dispatcher.DrainAsync()).ShouldBe(1);
            _events.ShouldBe(1);
        }

        public Task HandleAsync(IMessageContext<Due> context, CancellationToken cancellationToken)
        {
            _events++;
            _cause = context.CausationId;
            return Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            _lateness?.Dispose();
            if (_services is not null)
            {
                await _services.DisposeAsync();
            }
        }
    }
}
