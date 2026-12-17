using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Sagas;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Inbox.Tests;

public class SagaDeferralTests
{
    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task ADeferralRollsBackTheOrdinaryReceiptBeforeWorkerReplay(bool useOutbox, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAnOrdinarySubscriberBeforeASaga(useOutbox))
                .When(_ => scenario.WhenPaymentArrivesBeforeItsOrder())
                .Then(_ => scenario.ThenTheReceiptIsUncommitted())
                .And(_ => scenario.AndReplayCommitsOnlyAfterTheOrderExists())
                .BDDfy();
        }
    }

    public sealed record Placed : IEvent;
    public sealed record Paid : IEvent;
    public sealed record Recorded : IEvent;
    public sealed class State
    {
        public int Payments { get; set; }
    }

    public sealed class Checkout : IStartSagaHandler<State, Placed>, IContinueSagaHandler<State, Paid>
    {
        public Task HandleAsync(ISagaContext<State, Placed> context, CancellationToken token) => Task.CompletedTask;
        public Task HandleAsync(ISagaContext<State, Paid> context, CancellationToken token)
        {
            context.State.Payments++;
            return Task.CompletedTask;
        }
    }

    public sealed class Scenario : IAsyncDisposable, IEventHandler<Paid>, IEventHandler<Recorded>
    {
        private const string Source = "urn:orders";
        private readonly MessageEnvelope _payment = new("payment", "urn:bank", "paid", DateTimeOffset.UnixEpoch,
            "application/json", "conversation", null, JsonSerializer.SerializeToUtf8Bytes(new Paid()));
        private ServiceProvider _services = null!;
        private ReceivedMessageProcessor _receiver = null!;
        private bool _outbox;
        private int _ordinaryCalls;
        private int _publications;
        private string _receipt = null!;

        public void GivenAnOrdinarySubscriberBeforeASaga(bool useOutbox)
        {
            _outbox = useOutbox;
            var services = new ServiceCollection();
            services.AddSingleton<IEventHandler<Paid>>(this);
            services.AddSingleton<IEventHandler<Recorded>>(this);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri(Source);
                routes.UseDirect(direct =>
                {
                    direct.Publish<Placed>();
                    direct.Publish<Recorded>();
                });
                if (useOutbox)
                {
                    routes.UseOutbox(options =>
                    {
                        options.For<Paid>();
                        options.UseInMemoryStore();
                    });
                }
                else
                {
                    routes.UseInbox(options =>
                    {
                        options.For<Paid>();
                        options.UseInMemoryStore();
                    });
                }
                routes.UseSagas(sagas =>
                {
                    sagas.UseInMemoryStore();
                    sagas.Add<Checkout, State>().Named("order").WhenMissing(SagaMissingState.Defer)
                        .StartsWith<Placed>(_ => "one").ContinuesWith<Paid>(_ => "one");
                });
            });
            _services = services.BuildServiceProvider(validateScopes: true);
            _receiver = new ReceivedMessageProcessor(new Dictionary<string, Type> { ["paid"] = typeof(Paid) },
                new SystemTextJsonMessageSerializer(), _services.GetRequiredService<HandlerRunner>());
        }

        public Task HandleAsync(IMessageContext<Paid> context, CancellationToken token)
        {
            _ordinaryCalls++;
            _receipt = DeliveryInfo.Current!.Metadata.Identity.StorageKey;
            return _outbox ? context.PublishAsync(new Recorded(), token) : Task.CompletedTask;
        }

        public Task HandleAsync(IMessageContext<Recorded> context, CancellationToken token)
        {
            _publications++;
            return Task.CompletedTask;
        }

        public async Task WhenPaymentArrivesBeforeItsOrder()
        {
            var error = await Assert.ThrowsAsync<RetryableDeliveryException>(() => _receiver.ProcessWithDeferralAsync(_payment));
            error.ReasonCode.ShouldBe("saga_missing");
        }

        private Task<bool> CommittedAsync()
        {
            var owner = DeliveryIdentity.ConsumerKey(Source);
            return _outbox
                ? ((IOutboxReceiptLookup)_services.GetRequiredService<IOutboxStore>()).IsCommittedAsync(owner, _receipt, default)
                : ((IInboxReceiptLookup)_services.GetRequiredService<IInboxStore>()).IsCommittedAsync(owner, _receipt, default);
        }

        public async Task ThenTheReceiptIsUncommitted()
        {
            _ordinaryCalls.ShouldBe(1);
            (await CommittedAsync()).ShouldBeFalse();
            _publications.ShouldBe(0);
        }

        public async Task AndReplayCommitsOnlyAfterTheOrderExists()
        {
            await _services.GetRequiredService<IEventRouter>().PublishAsync(new Placed());
            (await _receiver.ProcessWithDeferralAsync(_payment)).IsHandled.ShouldBeTrue();
            (await CommittedAsync()).ShouldBeTrue();
            (await _receiver.ProcessWithDeferralAsync(_payment)).IsHandled.ShouldBeTrue();
            _ordinaryCalls.ShouldBe(2);
            _publications.ShouldBe(_outbox ? 1 : 0);
            var saved = (await _services.GetRequiredService<ISagaStateStore>().FindAsync("order", "one")).ShouldNotBeNull();
            JsonSerializer.Deserialize<State>(saved.State!)!.Payments.ShouldBe(1);
        }

        public ValueTask DisposeAsync() => _services?.DisposeAsync() ?? default;
    }
}
