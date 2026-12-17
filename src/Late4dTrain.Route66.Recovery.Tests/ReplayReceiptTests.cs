using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;
using static Late4dTrain.Route66.Recovery.Tests.RecoveryStoreTests;

namespace Late4dTrain.Route66.Recovery.Tests;

public class ReplayReceiptTests
{
    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task AReceiptProtectsTheEffectAfterTheWorkerLosesItsCompletionCheckpoint(bool outbox, Guid id)
    {
        await using var scenario = new Scenario();
        this.Given(_ => scenario.GivenADeferredEvent(outbox, id))
            .When(_ => scenario.WhenTheLeaseExpiresBeforeCompletion())
            .Then(_ => scenario.ThenTheNextClaimOnlyRecoversTheCommittedReceipt(id))
            .BDDfy();
    }

    private sealed class Scenario : IEventHandler<Order>, ICommandHandler<Submit>, IDuplicateRecovery<Order>, IAsyncDisposable
    {
        private readonly Clock _clock = new();
        private ServiceProvider _provider = null!;
        private int _attempts;
        private readonly List<string?> _effects = new();
        private readonly List<string> _duplicates = new();
        private RecoveryDispatcher Worker => _provider.GetRequiredService<RecoveryDispatcher>();

        public async Task GivenADeferredEvent(bool outbox, Guid id)
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton<IEventHandler<Order>>(this);
            services.AddSingleton<ICommandHandler<Submit>>(this);
            services.AddSingleton<IDuplicateRecovery<Order>>(this);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:receipt-test");
                routes.UseDirect(direct => direct.Send<Submit>());
                if (outbox)
                    routes.UseOutbox(options => { options.For<Order>(); options.UseInMemoryStore(); });
                else
                    routes.UseInbox(options => { options.For<Order>(); options.UseInMemoryStore(); });
                routes.UseRecovery(options =>
                {
                    options.UseInMemoryStoreForTests();
                    options.Policy.InitialDelay = TimeSpan.FromSeconds(1);
                    options.Policy.JitterRatio = 0;
                    options.Policy.LeaseDuration = TimeSpan.FromSeconds(20);
                });
            });
            services.AddSingleton(sp => new BrokerEndpoint("shop", "orders", new ReceivedMessageProcessor(
                new Dictionary<string, Type> { ["order"] = typeof(Order) }, new SystemTextJsonMessageSerializer(),
                sp.GetRequiredService<HandlerRunner>())));
            _provider = services.BuildServiceProvider(validateScopes: true);
            await Worker.ProcessAsync(_provider.GetRequiredService<BrokerEndpoint>(), Input(id.ToString()));
            (await Worker.ListAsync()).Single().Status.ShouldBe(RecoveryStatus.Pending);
            _effects.ShouldBeEmpty();
        }

        public async Task WhenTheLeaseExpiresBeforeCompletion()
        {
            _clock.Advance(1);
            (await Worker.DrainAsync()).ShouldBe(1);
            (await Worker.ListAsync()).Single().Status.ShouldBe(RecoveryStatus.Leased);
            _effects.ShouldHaveSingleItem();
        }

        public async Task ThenTheNextClaimOnlyRecoversTheCommittedReceipt(Guid id)
        {
            (await Worker.DrainAsync()).ShouldBe(1);
            (await Worker.ListAsync()).Single().Status.ShouldBe(RecoveryStatus.Completed);
            _attempts.ShouldBe(2);
            _effects.ShouldHaveSingleItem().ShouldBe(id.ToString());
            _duplicates.ShouldHaveSingleItem().ShouldBe(id.ToString());
        }

        public async Task HandleAsync(IMessageContext<Order> context, CancellationToken token)
        {
            if (++_attempts == 1) throw new IOException("Projection unavailable");
            await context.SendAsync(new Submit(1), token);
            _clock.Advance(21);
        }

        public Task HandleAsync(IMessageContext<Submit> context, CancellationToken token)
        {
            _effects.Add(context.CausationId);
            return Task.CompletedTask;
        }

        public Task RecoverAsync(DeliveryInfo delivery, CancellationToken token)
        {
            _duplicates.Add(delivery.Metadata.MessageId);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => _provider?.DisposeAsync() ?? default;
    }
}
