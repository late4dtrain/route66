using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Sagas;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Inbox.Tests;

public class DeliveryBoundaryTests
{
    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void AQueryCannotReenterAnActiveReservation(bool outbox, Guid id)
    {
        using var scenario = new Scenario();
        this.Given(_ => scenario.GivenAStore(outbox, false))
            .When(_ => scenario.WhenSendingAsync(id, true))
            .Then(_ => scenario.ThenReentryFailsBeforeWaiting())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void TwoStoreWrappersCannotWaitOnTheSameParent(Guid id)
    {
        using var scenario = new Scenario();
        using var nested = new Scenario();
        this.Given(_ => scenario.GivenAStore(true, false))
            .And(_ => scenario.GivenAnotherProviderForTheSameStore(nested))
            .When(_ => scenario.WhenSendingAsync(id, true))
            .Then(_ => scenario.ThenReentryFailsBeforeWaiting())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false, false)]
    [InlineAutoData(false, true)]
    [InlineAutoData(true, false)]
    [InlineAutoData(true, true)]
    public void AStoreAndAnOpaqueWrapperCannotWaitOnEachOther(bool outbox, bool wrapParent, Guid id)
    {
        using var scenario = new Scenario();
        using var nested = new Scenario();
        this.Given(_ => scenario.GivenOneWrapperAndTheStoreItForwardsTo(nested, outbox, wrapParent))
            .When(_ => scenario.WhenSendingAsync(id, true))
            .Then(_ => scenario.ThenReentryFailsBeforeWaiting())
            .And(_ => scenario.ThenTheReservationWasReleasedAsync(id))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancellationOnAcquisitionPreventsInvocation(Guid id)
    {
        using var scenario = new Scenario();
        this.Given(_ => scenario.GivenAStore(true, true))
            .When(_ => scenario.WhenSendingAsync(id, false))
            .Then(_ => scenario.ThenNoCommandRan())
            .And(_ => scenario.ThenTheReservationWasReleasedAsync(id))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData("throws")]
    [InlineAutoData("null")]
    [InlineAutoData("wrong")]
    public void CancellationDuringDecodingTakesPrecedenceOverRejection(string result, Guid id)
    {
        using var scenario = new Scenario();
        this.Given(_ => scenario.GivenACancellingSerializer(result))
            .When(_ => scenario.WhenReceivingAsync(id))
            .Then(_ => scenario.ThenNoCommandRan())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ACancelledSagaAttemptCannotSave(Guid id)
    {
        using var scenario = new Scenario();
        this.Given(_ => scenario.GivenACancellingSaga())
            .When(_ => scenario.WhenSendingAsync(id, false))
            .Then(_ => scenario.ThenTheStepWasNotSavedAsync())
            .BDDfy();
    }

    private sealed record Submit(bool Reenter) : ICommand;
    private sealed record Inspect(string Parent) : IQuery<int>;
    private sealed class State { }

    private sealed class ForwardingInbox(IInboxStore inner) : IInboxStore
    {
        public Task InitializeAsync(CancellationToken token) => inner.InitializeAsync(token);
        public Task<IInboxTransaction?> BeginAsync(string owner, string id, CancellationToken token) =>
            inner.BeginAsync(owner, id, token);
        public Task<int> PurgeAsync(string owner, TimeSpan retention, int count, CancellationToken token) =>
            inner.PurgeAsync(owner, retention, count, token);
    }

    private sealed class Scenario : ICommandHandler<Submit>, IQueryHandler<Inspect, int>, IStartSagaHandler<State, Submit>,
        IMessageSerializer, IOutboxStore, IDisposable
    {
        private readonly ServiceCollection _services = new();
        private readonly CancellationTokenSource _stop = new();
        private InMemoryOutboxStore _store = new();
        private IRoute66Router? _nested;
        private ServiceProvider _provider = null!;
        private Exception? _error;
        private int _calls;
        private bool _cancelAtBegin;
        private string? _response;

        public void GivenAStore(bool outbox, bool cancelAtBegin)
        {
            _cancelAtBegin = cancelAtBegin;
            BuildProvider(routes =>
            {
                if (outbox)
                {
                    routes.UseOutbox(o => o.UseStore(this));
                }
                else
                {
                    routes.UseInbox(i => i.UseInMemoryStore());
                }
            });
        }

        public void GivenOneWrapperAndTheStoreItForwardsTo(Scenario nested, bool outbox, bool wrapParent)
        {
            var direct = wrapParent ? nested : this;
            var wrapped = wrapParent ? this : nested;
            if (outbox)
            {
                direct.BuildProvider(routes => routes.UseOutbox(o => o.UseStore(wrapped._store)));
                wrapped.GivenAStore(true, false);
            }
            else
            {
                var inbox = new InMemoryInboxStore();
                direct.BuildProvider(routes => routes.UseInbox(i => i.UseStore(inbox)));
                wrapped.BuildProvider(routes => routes.UseInbox(i => i.UseStore(new ForwardingInbox(inbox))));
            }
            _nested = nested.Router;
        }

        private void BuildProvider(Action<Route66Builder> selectStore)
        {
            _services.AddSingleton<ICommandHandler<Submit>>(this);
            _services.AddSingleton<IQueryHandler<Inspect, int>>(this);
            _services.AddRoute66(routes =>
            {
                routes.UseDirect(d =>
                {
                    d.Send<Submit>();
                    d.Query<Inspect>();
                });
                selectStore(routes);
            });
            _provider = _services.BuildServiceProvider(true);
        }

        public void GivenAnotherProviderForTheSameStore(Scenario nested)
        {
            nested._store = _store;
            nested.GivenAStore(true, false);
            _nested = nested.Router;
        }

        public void GivenACancellingSerializer(string response)
        {
            _response = response;
            _services.AddSingleton<ICommandHandler<Submit>>(this);
            _services.AddRoute66(_ => { });
            _provider = _services.BuildServiceProvider(true);
        }

        public void GivenACancellingSaga()
        {
            _services.AddSingleton(this);
            _services.AddRoute66(routes =>
            {
                routes.UseDirect(d => d.Send<Submit>());
                routes.UseSagas(sagas =>
                {
                    sagas.UseInMemoryStore();
                    sagas.Add<Scenario, State>().Named("orders").StartsWith<Submit>(_ => "key");
                });
            });
            _provider = _services.BuildServiceProvider(true);
        }

        public async Task WhenSendingAsync(Guid id, bool reenter)
        {
            _stop.CancelAfter(TimeSpan.FromSeconds(3));
            using var sending = MessageScope.BeginSendingAs(new MessageMetadata(id.ToString(), "order", null));
            _error = await Record.ExceptionAsync(() => Router.SendAsync(new Submit(reenter), _stop.Token));
        }

        public async Task WhenReceivingAsync(Guid id)
        {
            var processor = new ReceivedMessageProcessor(new Dictionary<string, Type> { ["submit"] = typeof(Submit) },
                this, _provider.GetRequiredService<HandlerRunner>());
            var envelope = new MessageEnvelope(id.ToString(), "shop", "submit", DateTimeOffset.UtcNow,
                ContentType, "order", null, ReadOnlyMemory<byte>.Empty);
            _error = await Record.ExceptionAsync(() => processor.ProcessAsync(envelope, _stop.Token));
        }

        public void ThenReentryFailsBeforeWaiting()
        {
            _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("reserved by its caller");
            _calls.ShouldBe(1);
        }

        public void ThenNoCommandRan()
        {
            _error.ShouldBeOfType<OperationCanceledException>();
            _calls.ShouldBe(0);
        }

        public async Task ThenTheReservationWasReleasedAsync(Guid id)
        {
            var previous = _calls;
            _cancelAtBegin = false;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var sending = MessageScope.BeginSendingAs(new MessageMetadata(id.ToString(), "order", null));
            await Router.SendAsync(new Submit(false), timeout.Token);
            _calls.ShouldBe(previous + 1);
        }

        public async Task ThenTheStepWasNotSavedAsync()
        {
            _error.ShouldBeOfType<OperationCanceledException>();
            (await _provider.GetRequiredService<ISagaStateStore>().FindAsync("orders", "key")).ShouldBeNull();
        }

        private IRoute66Router Router => _provider.GetRequiredService<IRoute66Router>();

        public async Task HandleAsync(IMessageContext<Submit> context, CancellationToken token)
        {
            _calls++;
            if (context.Message.Reenter)
            {
                await context.QueryAsync<Inspect, int>(new Inspect(context.MessageId), token);
            }
        }

        public async Task<int> HandleAsync(IQueryContext<Inspect> context, CancellationToken token)
        {
            using var sending = MessageScope.BeginSendingAs(new MessageMetadata(context.Query.Parent, "order", null));
            await (_nested ?? Router).SendAsync(new Submit(false), token);
            return 0;
        }

        public Task HandleAsync(ISagaContext<State, Submit> context, CancellationToken token)
        {
            _stop.Cancel();
            return Task.CompletedTask;
        }

        public string ContentType => "application/json";
        public Task<string> SerializeAsync<T>(T message, CancellationToken token) => throw new NotSupportedException();

        public Task<object> DeserializeAsync(ReadOnlyMemory<byte> data, Type type, CancellationToken token)
        {
            _stop.Cancel();
            return _response switch
            {
                "throws" => throw new FormatException(),
                "null" => Task.FromResult<object>(null!),
                _ => Task.FromResult<object>(new object())
            };
        }

        public async Task<IOutboxTransaction?> BeginAsync(string owner, string id, CancellationToken token)
        {
            var transaction = await _store.BeginAsync(owner, id, token);
            if (_cancelAtBegin)
            {
                _stop.Cancel();
            }
            return transaction;
        }

        public Task InitializeAsync(CancellationToken token) => _store.InitializeAsync(token);
        public Task<OutboxBatch?> ClaimAsync(string owner, string? id, TimeSpan duration, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> AdvanceAsync(OutboxBatch batch, int next, bool completed, CancellationToken token) => throw new NotSupportedException();
        public Task DeferAsync(OutboxBatch batch, TimeSpan delay, CancellationToken token) => throw new NotSupportedException();
        public Task<int> PurgeAsync(string owner, TimeSpan retention, int count, CancellationToken token) => throw new NotSupportedException();

        public void Dispose()
        {
            _provider?.Dispose();
            _stop.Dispose();
        }
    }
}
