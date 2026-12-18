using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaDurableRecoveryTests
{
    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void AJsonStoreCanRoundTripTheWholeSagaRecord(bool versioned, string state, string messages, string history, string version)
    {
        var due = DateTimeOffset.UnixEpoch.AddTicks(1);
        if (versioned)
        {
            var record = new StoredSagaState(state, messages, history, version, due);
            JsonSerializer.Deserialize<StoredSagaState>(JsonSerializer.Serialize(record)).ShouldBeEquivalentTo(record);
        }
        else
        {
            var record = new SagaRecord(state, messages, history, due);
            JsonSerializer.Deserialize<SagaRecord>(JsonSerializer.Serialize(record)).ShouldBeEquivalentTo(record);
        }
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task ADirectRestartMustCarryForwardTheExactTerminalHead(bool changedByReplica, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAnInlineRestart(changedByReplica))
                .When(_ => scenario.WhenTheTerminalStepRestartsTheSameKey())
                .Then(_ => scenario.ThenOnlyTheCurrentHeadCanRestartTheSaga(changedByReplica))
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task AnEntirePageOfQuarantinedHeadsCannotStarveALaterKey(Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAnOrderWithAFailedSecondNotice(false))
                .When(_ => scenario.WhenTheAgeBudgetExpiresAheadOfMoreWork())
                .Then(_ => scenario.ThenOnlyTheLaterKeyIsDelivered())
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task ACheckpointSurvivesRestartQuarantineAndResume(bool terminal, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAnOrderWithAFailedSecondNotice(terminal))
                .When(_ => scenario.WhenAReplicaRetriesTheHead())
                .Then(_ => scenario.ThenOnlyTheSecondNoticeIsQuarantined())
                .And(_ => scenario.AndResumingTwiceDeliversOnlyTheRemainingSuffix())
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task AnExpiredOrReplacedDeadlineCannotAdvanceState(bool replace, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAnActiveOrderWithADeadline())
                .When(_ => scenario.WhenAnotherReplicaCancelsOrReplacesDuringTheCallback(replace))
                .Then(_ => scenario.ThenTheStaleCallbackCannotCommit(replace))
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task AGenericDeadlineCanSurviveAnAssemblyVersionChangeOnly(bool rename, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAnActiveOrderWithADeadline())
                .When(_ => scenario.WhenTheContinuationAssemblyChanges(rename))
                .Then(_ => scenario.ThenTheDeadlineAdvancesOnlyForTheSameAssembly(rename))
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData("legacy")]
    [InlineAutoData("wire")]
    [InlineAutoData("wrong-kind")]
    [InlineAutoData("future")]
    public async Task UpgradingTheContinuationPreservesItsIdentityAndOccurrence(string mode, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAnActiveOrderWithADeadline())
                .When(_ => scenario.WhenTheContinuationHasAnOlderName(mode))
                .Then(_ => scenario.ThenOnlyTheMappedContinuationRuns(mode))
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task ADeadlineLeaseExpiryRepeatsTheSameIdInAFreshScope(Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAnActiveOrderWithADeadline())
                .When(_ => scenario.WhenTheFirstLeaseExpiresDuringTheCallback())
                .Then(_ => scenario.ThenOnlyTheSecondLeaseCommits())
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public async Task ACompletionMarkerProtectsOldStartsAcrossKeyReuse(bool reuse, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenACompletedOrder(reuse))
                .When(_ => scenario.WhenAnOldAndANewStartArrive(reuse))
                .Then(_ => scenario.ThenOnlyTheNewStartCanPassTheReuseRule(reuse))
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData(SagaMissingState.Skip)]
    [InlineAutoData(SagaMissingState.Reject)]
    [InlineAutoData(SagaMissingState.Defer)]
    public async Task AnEarlyPaymentObeysTheMissingStatePolicy(SagaMissingState policy, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAnEmptyStore(policy))
                .When(_ => scenario.WhenPaymentArrivesBeforeTheOrder(policy))
                .Then(_ => scenario.ThenTheDeferredMessageCanRunAfterTheStart())
                .BDDfy();
        }
    }

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(1, 0, 10)]
    [InlineData(2, 10, 9)]
    public void InvalidSendBudgetsFailFast(int attempts, int delay, int age) =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SagaSendRetryPolicy(attempts, TimeSpan.FromSeconds(delay), TimeSpan.FromSeconds(age)));

    public sealed record Open(bool Notices = false, bool Terminal = false, bool Timer = false, bool Restart = false) : IEvent;
    public sealed record Close : IEvent;
    public sealed record Change(bool Replace) : IEvent;
    public sealed record Payment<T>(T Value) : IEvent;
    public sealed record Notice(string Name) : IEvent;

    public sealed class State
    {
        public int Total { get; set; }
    }

    public sealed class Workflow(Scenario scenario) : IStartSagaHandler<State, Open>, IContinueSagaHandler<State, Change>,
        IContinueSagaHandler<State, Payment<int>>, IEndSagaHandler<State, Close>
    {
        public async Task HandleAsync(ISagaContext<State, Open> context, CancellationToken token)
        {
            scenario.Starts++;
            if (context.Message.Restart)
            {
                await context.PublishAsync(new Open(), token);
                context.Finish();
            }
            if (context.Message.Timer)
            {
                context.SetDeadline("payment", scenario.Now.AddMinutes(1), new Payment<int>(1));
            }
            if (context.Message.Notices)
            {
                foreach (var name in new[] { "A", "B", "C" })
                {
                    await context.PublishAsync(new Notice(name), token);
                }
            }
            if (context.Message.Terminal)
            {
                context.Finish();
            }
        }

        public Task HandleAsync(ISagaContext<State, Close> context, CancellationToken token) => Task.CompletedTask;

        public Task HandleAsync(ISagaContext<State, Change> context, CancellationToken token)
        {
            if (context.Message.Replace)
            {
                context.SetDeadline("payment", scenario.Now.AddMinutes(1), new Payment<int>(2));
            }
            else
            {
                context.CancelDeadline("payment").ShouldBeTrue();
            }
            return Task.CompletedTask;
        }

        public async Task HandleAsync(ISagaContext<State, Payment<int>> context, CancellationToken token)
        {
            scenario.Payments.Add((context.MessageId, this));
            scenario.Occurrence = ((IMessageMetadataContext)context).Metadata.Event.OccurredAt;
            if (scenario.Block && scenario.Payments.Count == 1)
            {
                scenario.Entered.SetResult();
                await scenario.Release.Task.WaitAsync(token);
            }
            context.State.Total += context.Message.Value;
        }
    }

    public sealed class Scenario : TimeProvider, IAsyncDisposable, IEventHandler<Notice>, IEventHandler<Open>
    {
        private readonly InMemorySagaStateStore _store = new();
        private readonly List<(string Name, string Id)> _sent = new();
        private readonly List<ServiceProvider> _providers = new();
        private bool _fail = true;
        private bool _replace;
        private StoredSagaState? _replacement;
        private SagaPendingSend _quarantined = null!;
        private ServiceProvider App => _providers.Last();
        private SagaRecoveryOperations Recovery => App.GetRequiredService<SagaRecoveryOperations>();
        private async Task<WorkSample> WorkAsync() =>
            (await App.GetRequiredService<IWorkProbe>().ReadAsync(Now, default)).ShouldNotBeNull();
        internal DateTimeOffset Now { get; private set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
        internal int Starts;
        internal bool Block;
        internal List<(string Id, Workflow Workflow)> Payments { get; } = new();
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal DateTimeOffset? Occurrence;
        private string _deadlineId = null!;
        private string _deadlineVersion = null!;

        private void Build(SagaMissingState missing = SagaMissingState.Skip, bool reuse = true, bool upgrade = false)
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(this);
            services.AddSingleton(this);
            services.AddSingleton<IEventHandler<Notice>>(this);
            services.AddSingleton<IEventHandler<Open>>(this);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:orders");
                routes.UseDirect(direct =>
                {
                    direct.Publish<Open>();
                    direct.Publish<Close>();
                    direct.Publish<Change>();
                    direct.Publish<Notice>();
                    direct.Publish<Payment<int>>();
                });
                routes.UseSagas(sagas =>
                {
                    sagas.HandledMessageIdsToKeep = 1;
                    sagas.SendRetryPolicy = new SagaSendRetryPolicy(2, TimeSpan.FromSeconds(10), TimeSpan.FromHours(1));
                    sagas.UseStore(_store);
                    if (upgrade)
                    {
                        static Payment<int> Upgrade(JsonElement body) => new(body.GetProperty("Value").GetInt32() + 4);
                        sagas.MapLegacyEvent<Payment<int>>("Old.Payment, Shop", Upgrade);
                        sagas.MapSavedEvent<Payment<int>>("shop.payment.v1", Upgrade);
                    }
                    sagas.Add<Workflow, State>().Named("orders").WhenMissing(missing)
                        .RetainCompletion(TimeSpan.FromHours(1), allowKeyReuse: reuse)
                        .StartsWith<Open>(_ => "one")
                        .ContinuesWith<Change>(_ => "one")
                        .ContinuesWith<Payment<int>>(_ => "one")
                        .EndsWith<Close>(_ => "one");
                });
            });
            _providers.Add(services.BuildServiceProvider(validateScopes: true));
        }

        private async Task SendAsync<T>(T message, string id = "original") where T : IEvent
        {
            using var identity = MessageScope.BeginSendingAs(new MessageMetadata(id, "conversation", null));
            await App.GetRequiredService<IEventRouter>().PublishAsync(message);
        }

        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken token)
        {
            _sent.Add((context.Message.Name, context.MessageId));
            if (_fail && context.Message.Name == "B")
            {
                throw new IOException();
            }
            return Task.CompletedTask;
        }

        public async Task HandleAsync(IMessageContext<Open> context, CancellationToken token)
        {
            if (!_replace || context.Message.Restart)
            {
                return;
            }
            var prior = (await _store.FindAsync("orders", "one", token)).ShouldNotBeNull();
            var history = SagaHistory.Read(prior);
            history.InstanceId = "replacement";
            history.Markers = null;
            var record = history.Record("{}", prior.UnsentMessages);
            await _store.UpdateAsync("orders", "one", record, prior.Version, token);
            _replacement = await _store.FindAsync("orders", "one", token);
        }

        public void GivenAnInlineRestart(bool changedByReplica)
        {
            Build();
            _replace = changedByReplica;
        }

        public Task WhenTheTerminalStepRestartsTheSameKey() => SendAsync(new Open(Restart: true));

        public async Task ThenOnlyTheCurrentHeadCanRestartTheSaga(bool changedByReplica)
        {
            var saved = (await _store.FindAsync("orders", "one")).ShouldNotBeNull();
            saved.State.ShouldNotBeNull();
            if (changedByReplica)
            {
                Starts.ShouldBe(1);
                saved.ShouldBeEquivalentTo(_replacement);
            }
            else
            {
                saved.UnsentMessages.ShouldBeNull();
                SagaHistory.Read(saved).Markers.ShouldNotBeNull().ShouldHaveSingleItem();
                Starts.ShouldBe(2);
            }
        }

        public async Task GivenAnOrderWithAFailedSecondNotice(bool terminal)
        {
            Build();
            await SendAsync(new Open(Notices: true, Terminal: terminal));
            _sent.Select(item => item.Name).ShouldBe(new[] { "A", "B" });
            var pending = (await Recovery.PreviewAsync("orders", "one")).ShouldNotBeNull();
            pending.Attempts.ShouldBe(1);
            pending.RetryAt.ShouldBe(Now.AddSeconds(10));
            await SendAsync(new Open());
            Starts.ShouldBe(1);
            var blocked = await Assert.ThrowsAsync<SagaSendBlockedException>(() => SendAsync(new Payment<int>(3), "new"));
            blocked.IsQuarantined.ShouldBeFalse();
        }

        public async Task WhenAReplicaRetriesTheHead()
        {
            Build();
            (await Recovery.DrainAsync()).ShouldBe(0);
            Now = Now.AddSeconds(10);
            (await Recovery.DrainAsync()).ShouldBe(1);
            (await Recovery.DrainAsync()).ShouldBe(0);
        }

        public async Task WhenTheAgeBudgetExpiresAheadOfMoreWork()
        {
            Now = Now.AddHours(2);
            await Recovery.DrainAsync();
            var blocked = (await _store.FindAsync("orders", "one")).ShouldNotBeNull();
            (await Recovery.PreviewAsync("orders", "one")).ShouldNotBeNull().ReasonCode.ShouldBe("max_age");
            for (var i = 0; i < 100; i++)
            {
                await _store.InsertAsync("orders", $"quarantined-{i:D3}", blocked);
            }
            var history = SagaHistory.Read(blocked);
            history.Failure = null;
            var notice = UnsentMessages.Event(new Notice("later"), new MessageMetadata("later", "order", null), "input");
            await _store.InsertAsync("orders", "z", history.Record("{}", UnsentMessages.Append(null, [notice])));
            (await Recovery.DrainAsync()).ShouldBe(1);
        }

        public async Task ThenOnlyTheLaterKeyIsDelivered()
        {
            _sent.Select(item => item.Name).ShouldBe(new[] { "A", "B", "later" });
            var first = await Recovery.ListAsync("orders", pageSize: 100);
            first.Items.Count.ShouldBe(100);
            first.Items.All(send => send.Quarantined).ShouldBeTrue();
            var second = await Recovery.ListAsync("orders", first.AfterKey);
            second.Items.ShouldHaveSingleItem().Quarantined.ShouldBeTrue();
            second.AfterKey.ShouldBeNull();
            var before = await WorkAsync();
            before.Quarantined.ShouldBe(101);
            before.Estimated.ShouldBeFalse();
            var blocked = (await _store.FindAsync("orders", "one")).ShouldNotBeNull();
            for (var i = 0; i < 160; i++)
                await _store.InsertAsync("orders", $"extra-{i:D3}", blocked);
            var bounded = await WorkAsync();
            bounded.Estimated.ShouldBeTrue();
            bounded.Quarantined.ShouldBe(256);
        }

        public async Task ThenOnlyTheSecondNoticeIsQuarantined()
        {
            await _store.InsertAsync("orders", "corrupt", new SagaRecord(null, "[]", "{}"));
            var record = (await _store.FindAsync("orders", "one")).ShouldNotBeNull();
            await _store.InsertAsync("orders", "bad-text", new SagaRecord(null, record.UnsentMessages, "\uD800"));
            var foreign = SagaHistory.Read(record);
            foreign.Owner = "urn:unrelated";
            await _store.InsertAsync("orders", "foreign", foreign.Record(record.State, record.UnsentMessages));
            var sample = await WorkAsync();
            sample.Estimated.ShouldBeTrue();
            sample.Quarantined.ShouldBe(1);
            var page = await Recovery.ListAsync("orders", pageSize: 1);
            page.AfterKey.ShouldNotBeNull().ShouldNotBe("one");
            _quarantined = page.Items.ShouldHaveSingleItem();
            _quarantined.SagaKey.ShouldBe("one");
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Recovery.ResumeAsync("orders", "foreign", _quarantined.Revision, "restore", "fixed"));
            _quarantined.Quarantined.ShouldBeTrue();
            _quarantined.Attempts.ShouldBe(2);
            _quarantined.MessageId.ShouldBe(_sent[1].Id);
            _sent.Select(item => item.Name).ShouldBe(new[] { "A", "B", "B" });
            await Assert.ThrowsAsync<SagaConflictException>(() => Recovery.ResumeAsync("orders", "one", "stale", "restore", "fixed"));
            var blocked = await Assert.ThrowsAsync<SagaSendBlockedException>(() => SendAsync(new Payment<int>(4), "new"));
            blocked.IsQuarantined.ShouldBeTrue();
        }

        public async Task AndResumingTwiceDeliversOnlyTheRemainingSuffix()
        {
            _fail = false;
            var result = await Recovery.ResumeAsync("orders", "one", _quarantined.Revision, "restore", "fixed");
            Build();
            (await Recovery.DrainAsync()).ShouldBe(1);
            Build();
            (await Recovery.ResumeAsync("orders", "one", _quarantined.Revision, "restore", "fixed")).ShouldBeEquivalentTo(result);
            var audit = (await Recovery.AuditAsync("orders", "one")).ShouldHaveSingleItem();
            audit.PreviousAttempts.ShouldBe(2);
            _sent.Select(item => item.Name).ShouldBe(new[] { "A", "B", "B", "B", "C" });
            _sent.Where(item => item.Name == "B").Select(item => item.Id).Distinct().ShouldHaveSingleItem();
        }

        public async Task GivenAnActiveOrderWithADeadline()
        {
            Build();
            await SendAsync(new Open(Timer: true));
            Build();
            Block = true;
            (await WorkAsync()).Due.ShouldBe(0);
            (await Recovery.DrainAsync()).ShouldBe(0);
            Now = Now.AddMinutes(1);
            var due = await WorkAsync();
            due.Due.ShouldBe(1);
            due.OldestOverdueSchedule.ShouldBe(Now);
        }

        public async Task WhenAnotherReplicaCancelsOrReplacesDuringTheCallback(bool replace)
        {
            var active = Recovery.DrainAsync();
            await Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var claimed = await WorkAsync();
            claimed.Leased.ShouldBe(1);
            claimed.Due.ShouldBe(0);
            claimed.OldestOverdueSchedule.ShouldBe(Now);
            await SendAsync(new Change(replace), "change");
            Release.SetResult();
            await active;
            Now = Now.AddMinutes(1);
            await Recovery.DrainAsync();
        }

        public async Task WhenTheContinuationHasAnOlderName(string mode)
        {
            Block = false;
            var saved = (await _store.FindAsync("orders", "one")).ShouldNotBeNull();
            var history = SagaHistory.Read(saved);
            var deadline = history.Deadlines!.ShouldHaveSingleItem();
            _deadlineId = deadline.MessageId;
            deadline.Version = mode switch { "legacy" => 0, "future" => 2, _ => 1 };
            deadline.Kind = mode switch { "legacy" => null, "wrong-kind" => "command", _ => "event" };
            deadline.Contract = mode == "legacy" ? "Old.Payment, Shop" : "shop.payment.v1";
            deadline.Event = mode == "legacy" ? null : new EventMetadata(DateTimeOffset.UnixEpoch);
            _deadlineVersion = await _store.UpdateAsync("orders", "one", history.Record(saved.State, null), saved.Version);
            Build(upgrade: true);
            await Recovery.DrainAsync();
        }

        public async Task ThenOnlyTheMappedContinuationRuns(string mode)
        {
            if (mode is "wrong-kind" or "future")
            {
                Payments.ShouldBeEmpty();
                var saved = (await _store.FindAsync("orders", "one")).ShouldNotBeNull();
                if (mode == "future") saved.Version.ShouldBe(_deadlineVersion);
                else
                {
                    var timer = (await Recovery.ListDeadlinesAsync("orders", "one")).ShouldHaveSingleItem();
                    timer.Quarantined.ShouldBeTrue();
                    timer.ReasonCode.ShouldBe("mapping");
                }
                return;
            }
            (await TotalAsync()).ShouldBe(5);
            Payments.ShouldHaveSingleItem().Item1.ShouldBe(_deadlineId);
            Occurrence.ShouldBe(mode == "legacy" ? null : DateTimeOffset.UnixEpoch);
        }

        public async Task WhenTheContinuationAssemblyChanges(bool rename)
        {
            Block = false;
            var saved = (await _store.FindAsync("orders", "one")).ShouldNotBeNull();
            var history = SagaHistory.Read(saved);
            var deadline = history.Deadlines!.ShouldHaveSingleItem();
            var assembly = typeof(int).Assembly.GetName();
            var version = $"Version={assembly.Version}";
            deadline.Contract.ShouldContain(version);
            deadline.Contract = deadline.Contract.Replace(version, "Version=1.0.0.0");
            if (rename)
            {
                deadline.Contract = deadline.Contract.Replace(assembly.Name!, "OtherAssembly");
            }
            await _store.UpdateAsync("orders", "one", history.Record(saved.State, null), saved.Version);
            await Recovery.DrainAsync();
        }

        public async Task ThenTheDeadlineAdvancesOnlyForTheSameAssembly(bool rename)
        {
            (await TotalAsync()).ShouldBe(rename ? 0 : 1);
            var saved = (await _store.FindAsync("orders", "one")).ShouldNotBeNull();
            saved.MaintenanceAt.HasValue.ShouldBe(rename);
        }

        public async Task ThenTheStaleCallbackCannotCommit(bool replace)
        {
            (await TotalAsync()).ShouldBe(replace ? 2 : 0);
            (await Recovery.DrainAsync()).ShouldBe(0);
        }

        public async Task WhenTheFirstLeaseExpiresDuringTheCallback()
        {
            var active = Recovery.DrainAsync();
            await Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Now = Now.AddMinutes(3);
            await _providers.First().GetRequiredService<SagaRecoveryOperations>().DrainAsync();
            Release.SetResult();
            await active;
        }

        public async Task ThenOnlyTheSecondLeaseCommits()
        {
            var stale = App.GetRequiredService<IWorkerProbe>().Read();
            stale.LeaseLosses.ShouldBe(1);
            stale.LastProgress.ShouldBeNull();
            _providers.First().GetRequiredService<IWorkerProbe>().Read().LastProgress.ShouldBe(Now);
            Payments.Count.ShouldBe(2);
            Payments[0].Id.ShouldBe(Payments[1].Id);
            Payments[0].Workflow.ShouldNotBeSameAs(Payments[1].Workflow);
            (await TotalAsync()).ShouldBe(1);
        }

        public async Task GivenACompletedOrder(bool reuse)
        {
            Build(reuse: reuse);
            await SendAsync(new Open(Timer: true));
            await SendAsync(new Close(), "finish");
            Build(reuse: reuse);
        }

        public async Task WhenAnOldAndANewStartArrive(bool reuse)
        {
            await SendAsync(new Open());
            Starts.ShouldBe(1);
            if (reuse)
            {
                await SendAsync(new Open(), "replacement");
                await SendAsync(new Open());
            }
            else
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(new Open(), "replacement"));
            }
        }

        public async Task ThenOnlyTheNewStartCanPassTheReuseRule(bool reuse)
        {
            Starts.ShouldBe(reuse ? 2 : 1);
            Now = Now.AddHours(2);
            await Recovery.DrainAsync();
            Payments.ShouldBeEmpty();
            if (!reuse)
            {
                (await _store.FindAsync("orders", "one")).ShouldBeNull();
                await SendAsync(new Open(), "replacement");
            }
            Starts.ShouldBe(2);
        }

        public void GivenAnEmptyStore(SagaMissingState policy) => Build(policy);

        private ReceivedMessageProcessor Processor => new(new Dictionary<string, Type> { ["pay"] = typeof(Payment<int>) },
            new SystemTextJsonMessageSerializer(), App.GetRequiredService<HandlerRunner>());
        private MessageEnvelope Envelope => new("payment", "urn:bank", "pay", Now,
            "application/json", "conversation", null, JsonSerializer.SerializeToUtf8Bytes(new Payment<int>(7)));

        public async Task WhenPaymentArrivesBeforeTheOrder(SagaMissingState policy)
        {
            if (policy == SagaMissingState.Defer)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(new Payment<int>(7)));
                var error = await Assert.ThrowsAsync<RetryableDeliveryException>(() => Processor.ProcessWithDeferralAsync(Envelope));
                error.ReasonCode.ShouldBe("saga_missing");
            }
            else
            {
                (await Processor.ProcessWithDeferralAsync(Envelope)).IsHandled.ShouldBe(policy == SagaMissingState.Skip);
            }
            Payments.ShouldBeEmpty();
        }

        public async Task ThenTheDeferredMessageCanRunAfterTheStart()
        {
            await SendAsync(new Open());
            (await Processor.ProcessWithDeferralAsync(Envelope)).IsHandled.ShouldBeTrue();
            (await TotalAsync()).ShouldBe(7);
        }

        private async Task<int> TotalAsync() =>
            JsonSerializer.Deserialize<State>((await _store.FindAsync("orders", "one"))!.State!)!.Total;

        public async ValueTask DisposeAsync()
        {
            Release.TrySetResult();
            foreach (var provider in _providers)
            {
                await provider.DisposeAsync();
            }
        }
    }
}
