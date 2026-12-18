using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Outbox.Tests;

public class ProducerOutboxTests
{
    [Theory]
    [AutoData]
    public async Task ProducerOnlyModeKeepsHandlersIndependentAndPersistsOneBatchAndOneSchedule(Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenTwoReplicas())
                .When(_ => scenario.WhenRetryingAfterCommit())
                .Then(_ => scenario.ThenTheDuplicateReturnsOriginalIdsWithoutCallingTheProducer())
                .And(_ => scenario.AndTheSecondWorkerDeliversOnlyAtTheDueTime())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task ExplicitIdsSurviveLookupAndScheduledDeliveryWithoutNormalization(Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenTwoReplicas())
                .When(_ => scenario.WhenUsingDistinctUnicodeIds())
                .Then(_ => scenario.ThenTheOriginalIdentitiesAreReplayed())
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task CancellationIsTransactionalAndHandlesCannotCancelAnotherGeneration(bool rollback, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenTwoReplicas())
                .When(_ => scenario.WhenCancellingASchedule(rollback))
                .Then(_ => scenario.ThenOnlyACommittedCancellationTakesEffect(rollback))
                .And(_ => scenario.AndExpiredHandlesCannotCancelANewSchedule())
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData("route")]
    [InlineAutoData("cancel")]
    [InlineAutoData("nested")]
    [InlineAutoData("failure")]
    [InlineAutoData("negative")]
    [InlineAutoData("overflow")]
    [InlineAutoData("utc-limit")]
    [InlineAutoData("identity")]
    [InlineAutoData("lossy-ids")]
    [InlineAutoData("invalid-schedule")]
    [InlineAutoData("duplicate-id")]
    [InlineAutoData("duplicate-before-serialization")]
    [InlineAutoData("early-commit")]
    [InlineAutoData("unreadable")]
    [InlineAutoData("unreadable-schedule")]
    public async Task InvalidOperationsRollBackAllPendingMessages(string failure, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenTwoReplicas())
                .When(_ => scenario.WhenTheCallbackFails(failure))
                .Then(_ => scenario.ThenTheOperationCanBeRetried(failure))
                .BDDfy();
        }
    }

    public sealed record Command(string Value) : ICommand;
    public sealed record Unknown : IEvent;
    public sealed class WriteOnly : IEvent
    {
        private WriteOnly() { }
        public string Text => "cannot be deserialised";
        public static WriteOnly Create() => new();
    }

    public sealed class Notice : IEvent
    {
        public string Text { get; set; } = "original";
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch.AddDays(1);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(int seconds) => _now = _now.AddSeconds(seconds);
    }

    public sealed class Scenario : IAsyncDisposable, ICommandHandler<Command>, IEventHandler<Notice>
    {
        private readonly Clock _clock = new();
        private readonly List<string> _deliveries = new();
        private readonly List<MessageMetadata> _messages = new();
        private ServiceProvider _first = null!;
        private ServiceProvider _second = null!;
        private ProducerResult _result = null!;
        private ProducerResult _duplicate = null!;
        private IOutboxWriter _writer = null!;
        private IProducerOutbox Producer => _first.GetRequiredService<IProducerOutbox>();
        private IProducerOutbox Replica => _second.GetRequiredService<IProducerOutbox>();
        private OutboxDispatcher Worker => _second.GetRequiredService<OutboxDispatcher>();
        private Exception? _error;
        private int _attempts;

        public void GivenTwoReplicas()
        {
            var store = new InMemoryOutboxStore(_clock);
            _first = Build(store);
            _second = Build(store);
            _first.GetService<ExecutionPolicySelector>().ShouldBeNull();
            _first.GetServices<IHostedService>().ShouldHaveSingleItem();
        }

        private ServiceProvider Build(IOutboxStore store)
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton<ICommandHandler<Command>>(this);
            services.AddSingleton<IEventHandler<Notice>>(this);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:orders");
                routes.UseDirect(direct =>
                {
                    direct.Send<Command>();
                    direct.Publish<Notice>();
                    direct.Publish<WriteOnly>();
                });
                routes.UseOutbox(options =>
                {
                    options.ProducerOnly = true;
                    options.UseStore(store);
                    options.Retention = TimeSpan.FromSeconds(2);
                });
            });
            return services.BuildServiceProvider(validateScopes: true);
        }

        private async Task ProduceAsync(IOutboxWriter writer, CancellationToken token)
        {
            _attempts++;
            _writer = writer;
            var notice = new Notice();
            await writer.SchedulePublishAsync(notice, TimeSpan.FromSeconds(10), token);
            notice.Text = "changed";
            await _first.GetRequiredService<ICommandRouter>().SendAsync(new Command("now"), token);
            _deliveries.ShouldBeEmpty();
        }

        private const string Composed = "A-\u00e9-\U0001f680";
        private const string Decomposed = "A-e\u0301-\U0001f680";

        public async Task WhenUsingDistinctUnicodeIds()
        {
            _result = await Producer.ExecuteAsync("order", "request", async (writer, token) =>
            {
                using (MessageScope.BeginSendingAs(new MessageMetadata(Composed, Decomposed, Composed)))
                    await writer.SendAsync(new Command("now"), token);
                using (MessageScope.BeginSendingAs(new MessageMetadata(Decomposed, Composed, Decomposed)))
                    await writer.SchedulePublishAsync(new Notice(), TimeSpan.FromSeconds(1), token);
            });
            _duplicate = await Replica.ExecuteAsync("order", "request", ProduceAsync);
        }

        public async Task ThenTheOriginalIdentitiesAreReplayed()
        {
            _attempts.ShouldBe(0);
            _result.MessageIds.ShouldBe(new[] { Composed, Decomposed });
            _duplicate.MessageIds.ShouldBe(_result.MessageIds);
            (await Replica.FindAsync("order", "request")).ShouldNotBeNull().MessageIds.ShouldBe(_result.MessageIds);
            _clock.Advance(1);
            (await Worker.DrainAsync()).ShouldBe(1);
            _messages.Select(m => m.MessageId).ShouldBe(_result.MessageIds);
            _messages.Select(m => m.CausationId).ShouldBe(_result.MessageIds);
            _messages.Select(m => m.CorrelationId).ShouldBe(new[] { Decomposed, Composed });
        }

        public async Task WhenRetryingAfterCommit()
        {
            using var conversation = MessageScope.BeginConversation("correlation");
            _result = await Producer.ExecuteAsync("order", "request", ProduceAsync);
            _clock.Advance(9);
            (await Worker.DrainAsync()).ShouldBe(0);
            _duplicate = await Replica.ExecuteAsync("order", "request", ProduceAsync);
        }

        public async Task ThenTheDuplicateReturnsOriginalIdsWithoutCallingTheProducer()
        {
            _result.Status.ShouldBe(ProducerStatus.Committed);
            _duplicate.Status.ShouldBe(ProducerStatus.AlreadyCommitted);
            _duplicate.MessageIds.ShouldBe(_result.MessageIds);
            _duplicate.Schedules.ShouldBe(_result.Schedules);
            _attempts.ShouldBe(1);
            _deliveries.ShouldBe(new[] { "now" });
            (await Producer.FindAsync("order", "request")).ShouldNotBeNull().Schedules.ShouldBe(_result.Schedules);
            await Assert.ThrowsAsync<ProducerConflictException>(() => Replica.ExecuteAsync("order", "different", ProduceAsync));
            await Assert.ThrowsAsync<InvalidOperationException>(() => _writer.PublishAsync(new Notice()));
        }

        public async Task AndTheSecondWorkerDeliversOnlyAtTheDueTime()
        {
            _clock.Advance(1);
            (await Producer.CancelAsync(_result.Schedules.Single())).ShouldBeFalse();
            (await Worker.DrainAsync()).ShouldBe(1);
            _deliveries.ShouldBe(new[] { "now", "original" });
            _messages.Select(m => m.MessageId).ShouldBe(_result.MessageIds, ignoreOrder: true);
            _messages.All(m => m.CorrelationId == "correlation").ShouldBeTrue();
        }

        public async Task WhenCancellingASchedule(bool rollback)
        {
            _result = await Producer.ExecuteAsync("order", "request", ProduceAsync);
            _error = await Record.ExceptionAsync(() => Replica.ExecuteAsync("cancel", "request", async (writer, token) =>
            {
                (await writer.CancelAsync(_result.Schedules.Single(), token)).ShouldBeTrue();
                if (rollback)
                {
                    throw new IOException();
                }
            }));
        }

        public async Task ThenOnlyACommittedCancellationTakesEffect(bool rollback)
        {
            if (rollback)
            {
                _error.ShouldBeOfType<IOException>();
            }
            else
            {
                _error.ShouldBeNull();
            }
            _clock.Advance(10);
            (await Worker.DrainAsync()).ShouldBe(rollback ? 1 : 0);
        }

        public async Task AndExpiredHandlesCannotCancelANewSchedule()
        {
            _clock.Advance(3);
            await Worker.DrainAsync();
            (await Producer.FindAsync("order", "request")).ShouldBeNull();
            _deliveries.Clear();
            var next = await Producer.ExecuteAsync("order", "request", ProduceAsync);
            (await Producer.CancelAsync(_result.Schedules.Single())).ShouldBeFalse();
            (await Producer.CancelAsync(next.Schedules.Single())).ShouldBeTrue();
            (await Replica.CancelAsync(next.Schedules.Single())).ShouldBeFalse();
        }

        public async Task WhenTheCallbackFails(string failure)
        {
            using var source = new CancellationTokenSource();
            _error = await Record.ExceptionAsync(() => Producer.ExecuteAsync("order", "request", async (writer, token) =>
            {
                await ProduceAsync(writer, token);
                switch (failure)
                {
                    case "cancel": source.Cancel(); break;
                    case "route": await writer.SchedulePublishAsync(new Unknown(), TimeSpan.Zero, token); break;
                    case "nested": await Replica.ExecuteAsync("nested", "request", ProduceAsync, token); break;
                    case "negative": await writer.ScheduleSendAsync(new Command("late"), TimeSpan.FromTicks(-1), token); break;
                    case "overflow": await writer.ScheduleSendAsync(new Command("late"), TimeSpan.MaxValue, token); break;
                    case "utc-limit": await writer.SchedulePublishAsync(new Notice(), DateTimeOffset.MaxValue, token); break;
                    case "unreadable": await writer.PublishAsync(WriteOnly.Create(), token); break;
                    case "unreadable-schedule": await writer.SchedulePublishAsync(WriteOnly.Create(), TimeSpan.Zero, token); break;
                    case "early-commit":
                        await writer.GetRequired<IOutboxTransaction>().CommitAsync(null, null, [], token);
                        break;
                    case "duplicate-id":
                    case "duplicate-before-serialization":
                        using (MessageScope.BeginSendingAs(new MessageMetadata("duplicate", "conversation", null)))
                        {
                            await writer.SendAsync(new Command("first"), token);
                        }
                        using (MessageScope.BeginSendingAs(new MessageMetadata("duplicate", "conversation", null)))
                        {
                            if (failure == "duplicate-before-serialization")
                                await writer.SchedulePublishAsync(WriteOnly.Create(), TimeSpan.Zero, token);
                            else
                                await writer.SchedulePublishAsync(new Notice(), TimeSpan.FromSeconds(5), token);
                        }
                        break;
                    case "lossy-ids":
                        foreach (var id in new[] { "A\ud800", "A\ud801" })
                        {
                            using var identity = MessageScope.BeginSendingAs(new MessageMetadata(id, "conversation", null));
                            await writer.SendAsync(new Command("one"), token);
                        }
                        break;
                    case "invalid-schedule":
                        using (MessageScope.BeginSendingAs(new MessageMetadata("child", "conversation", "cause\ud800")))
                        {
                            await writer.SchedulePublishAsync(new Notice(), TimeSpan.FromSeconds(5), token);
                        }
                        break;
                    case "identity":
                        using (MessageScope.BeginSendingAs(new MessageMetadata("", "correlation", null)))
                        {
                            await writer.PublishAsync(new Notice(), token);
                        }
                        break;
                    default: throw new IOException();
                }
            }, source.Token));
        }

        public async Task ThenTheOperationCanBeRetried(string failure)
        {
            var expected = failure switch
            {
                "cancel" => typeof(OperationCanceledException),
                "failure" => typeof(IOException),
                "unreadable" or "unreadable-schedule" => typeof(NotSupportedException),
                "negative" or "overflow" or "utc-limit" => typeof(ArgumentOutOfRangeException),
                _ => typeof(InvalidOperationException)
            };
            _error.ShouldNotBeNull().GetType().ShouldBe(expected);
            _clock.Advance(10);
            (await Worker.DrainAsync()).ShouldBe(0);
            (await Producer.FindAsync("order", "request")).ShouldBeNull();
            (await Producer.ExecuteAsync("order", "request", ProduceAsync)).Status.ShouldBe(ProducerStatus.Committed);
        }

        public Task HandleAsync(IMessageContext<Command> context, CancellationToken cancellationToken) => RecordDelivery(context.Message.Value);
        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken cancellationToken) => RecordDelivery(context.Message.Text);

        private Task RecordDelivery(string text)
        {
            _messages.Add(DeliveryInfo.Current!.Metadata);
            _deliveries.Add(text);
            return Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            if (_first is not null)
            {
                await _first.DisposeAsync();
                await _second.DisposeAsync();
            }
        }
    }
}
