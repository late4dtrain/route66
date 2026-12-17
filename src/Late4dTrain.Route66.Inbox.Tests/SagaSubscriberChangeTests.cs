using System.Text.Json;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Sagas;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Inbox.Tests;

public class SagaSubscriberChangeTests
{
    private readonly InMemorySagaStateStore _sagas = new();
    private readonly InMemoryInboxStore _inbox = new();
    private readonly InMemoryOutboxStore _outbox = new();
    private readonly Recorder _recorder = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARemovedSubscriberProtectsOnlyItsOwnWorkflowFromAnOldCancellation(bool useOutbox)
    {
        const string board = "order-board";
        const string other = "notifications";
        ServiceProvider Application(bool mixed)
        {
            var services = new ServiceCollection();
            services.AddSingleton(_recorder);
            services.AddKeyedSingleton<IEventHandler<OrderCancelled>>(other, _recorder);
            if (mixed) services.AddKeyedSingleton<IEventHandler<OrderCancelled>>(board, _recorder);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:orders");
                routes.RegisterEndpoint(board, [typeof(Opened), typeof(OrderCancelled)]);
                routes.RegisterEndpoint(other, [typeof(OrderCancelled)]);
                routes.UseSagas(options =>
                {
                    options.UseStore(_ => _sagas);
                    options.Add<Workflow, State>().Named("orders").Endpoint(board)
                        .StartsWith<Opened>(_ => "one")
                        .CancelsWith<OrderCancelled>(_ => "one");
                });
                if (useOutbox) routes.UseOutbox(o => o.UseStore(_outbox));
                else routes.UseInbox(o => o.UseStore(_inbox));
            });
            return services.BuildServiceProvider(validateScopes: true);
        }

        ReceivedMessageProcessor Receiver(IServiceProvider provider, string endpoint)
        {
            var routes = new Dictionary<string, Type> { ["cancel"] = typeof(OrderCancelled) };
            if (endpoint == board) routes.Add("open", typeof(Opened));
            return new(routes, new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>(),
                null, null, null, null, routes.Values, provider.GetEventEndpoint(endpoint));
        }

        MessageEnvelope Envelope(string id, string contract, byte[] body) =>
            new(id, "urn:producer", contract, DateTimeOffset.UtcNow, "application/json", "conversation", null, body);
        var cancellation = Envelope("cancel-A", "cancel", "{}"u8.ToArray());
        await using (var first = Application(mixed: true))
        {
            var initial = Receiver(first, board);
            Assert.True((await initial.ProcessAsync(Envelope("A", "open", JsonSerializer.SerializeToUtf8Bytes(new Opened("A"))))).IsHandled);
            Assert.True((await initial.ProcessAsync(cancellation)).IsHandled);
            Assert.Null(await _sagas.FindAsync("orders", "one"));
        }

        await using var updated = Application(mixed: false);
        var replacement = Receiver(updated, board);
        Assert.True((await replacement.ProcessAsync(Envelope("B", "open", JsonSerializer.SerializeToUtf8Bytes(new Opened("B"))))).IsHandled);
        Assert.True((await replacement.ReplayAsync(Envelope("cancel-A", "cancel", "{"u8.ToArray()))).IsHandled);
        Assert.True((await Receiver(updated, other).ProcessAsync(cancellation)).IsHandled);
        Assert.Equal(new[] { "A" }, _recorder.Cancelled);
        Assert.NotNull(await _sagas.FindAsync("orders", "one"));
        Assert.Equal(2, _recorder.OrdinaryCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APreviouslyMixedBrokerDeliveryIsRecognizedWithoutACacheOrReadableBody(bool useOutbox)
    {
        var routes = new Dictionary<string, Type> { ["cancel"] = typeof(OrderCancelled) };
        ReceivedMessageProcessor Receiver(IServiceProvider provider) =>
            new(routes, new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>());
        MessageEnvelope Envelope(string id, byte[] body) =>
            new(id, "urn:producer", "cancel", DateTimeOffset.UtcNow, "application/json", "conversation", null, body);

        await using (var mixed = Build(useOutbox, mixed: true))
        {
            await mixed.GetRequiredService<ICommandRouter>().SendAsync(new Open("A"));
            Assert.True((await Receiver(mixed).ProcessAsync(Envelope("cancel-A", "{}"u8.ToArray()))).IsHandled);
        }

        await using var updated = Build(useOutbox, mixed: false);
        await updated.GetRequiredService<ICommandRouter>().SendAsync(new Open("B"));
        var receiver = Receiver(updated);
        var unreadable = "{"u8.ToArray();
        Assert.True((await receiver.ProcessAsync(Envelope("cancel-A", unreadable))).IsHandled);
        Assert.False((await receiver.ProcessAsync(Envelope("cancel-B", unreadable))).IsHandled);
        Assert.Equal(new[] { "A" }, _recorder.Cancelled);
        Assert.NotNull(await _sagas.FindAsync("orders", "one"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RemovingTheLastOrdinaryHandlerCannotLetAStoredCancellationReachANewSaga(
        bool useOutbox, bool command)
    {
        async Task CancelAsync(IRoute66Router router, string id)
        {
            using var identity = MessageScope.BeginSendingAs(new MessageMetadata(id, "conversation", null));
            if (command)
            {
                await router.SendAsync(new CancelOrder());
            }
            else
            {
                await router.PublishAsync(new OrderCancelled());
            }
        }

        await using (var first = Build(useOutbox, mixed: true))
        {
            var router = first.GetRequiredService<IRoute66Router>();
            await router.SendAsync(new Open("A"));
            await CancelAsync(router, "cancel-A");
            Assert.Null(await _sagas.FindAsync("orders", "one"));
        }

        await using var second = Build(useOutbox, mixed: false);
        var updatedRouter = second.GetRequiredService<IRoute66Router>();
        await updatedRouter.SendAsync(new Open("B"));
        var replacement = await _sagas.FindAsync("orders", "one");
        Assert.NotNull(replacement);
        await CancelAsync(updatedRouter, "cancel-A");
        Assert.Equal(replacement.Version, (await _sagas.FindAsync("orders", "one"))?.Version);
        Assert.Equal(new[] { "A" }, _recorder.Cancelled);

        // A new identity must still run the saga normally.
        await CancelAsync(updatedRouter, "cancel-B");
        Assert.Equal(new[] { "A", "B" }, _recorder.Cancelled);
        Assert.Equal(1, _recorder.OrdinaryCalls);
    }

    private ServiceProvider Build(bool useOutbox, bool mixed)
    {
        var services = new ServiceCollection();
        services.AddSingleton(_recorder);
        if (mixed)
        {
            services.AddSingleton<IEventHandler<OrderCancelled>>(_recorder);
        }

        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:orders");
            routes.UseDirect(direct =>
            {
                direct.Send<Open>();
                direct.Send<CancelOrder>();
                direct.Publish<OrderCancelled>();
            });
            routes.UseSagas(options =>
            {
                options.UseStore(_ => _sagas);
                options.Add<Workflow, State>().Named("orders")
                    .StartsWith<Open>(_ => "one")
                    .CancelsWith<CancelOrder>(_ => "one")
                    .CancelsWith<OrderCancelled>(_ => "one");
            });
            if (useOutbox)
            {
                routes.UseOutbox(o => o.UseStore(_outbox));
            }
            else
            {
                routes.UseInbox(o => o.UseStore(_inbox));
            }
        });
        if (mixed)
        {
            var adapter = services.Single(d => d.ServiceType == typeof(ICommandHandler<CancelOrder>));
            services[services.IndexOf(adapter)] = ServiceDescriptor.Transient<ICommandHandler<CancelOrder>>(p =>
                new Decorator(_recorder, (ICommandHandler<CancelOrder>)ActivatorUtilities.CreateInstance(p, adapter.ImplementationType!)));
        }
        return services.BuildServiceProvider(validateScopes: true);
    }

    public sealed record Open(string Instance) : ICommand;
    public sealed record Opened(string Instance) : IEvent;
    public sealed record CancelOrder : ICommand;
    public sealed record OrderCancelled : IEvent;
    public sealed class State { public string Instance { get; set; } = ""; }

    public sealed class Workflow(Recorder recorder) : IStartSagaHandler<State, Open>, IStartSagaHandler<State, Opened>,
        ICancelSagaHandler<State, CancelOrder>, ICancelSagaHandler<State, OrderCancelled>
    {
        public Task HandleAsync(ISagaContext<State, Opened> context, CancellationToken token)
        {
            context.State.Instance = context.Message.Instance;
            return Task.CompletedTask;
        }

        public Task HandleAsync(ISagaContext<State, Open> context, CancellationToken token)
        {
            context.State.Instance = context.Message.Instance;
            return Task.CompletedTask;
        }

        public Task HandleAsync(ISagaContext<State, CancelOrder> context, CancellationToken token) => Cancel(context.State);
        public Task HandleAsync(ISagaContext<State, OrderCancelled> context, CancellationToken token) => Cancel(context.State);
        private Task Cancel(State state)
        {
            recorder.Cancelled.Add(state.Instance);
            return Task.CompletedTask;
        }
    }

    public sealed class Recorder : IEventHandler<OrderCancelled>
    {
        public List<string> Cancelled { get; } = new();
        public int OrdinaryCalls { get; set; }
        public Task HandleAsync(IMessageContext<OrderCancelled> context, CancellationToken token)
        {
            OrdinaryCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class Decorator(Recorder recorder, ICommandHandler<CancelOrder> inner) : ICommandHandler<CancelOrder>
    {
        public Task HandleAsync(IMessageContext<CancelOrder> context, CancellationToken token)
        {
            recorder.OrdinaryCalls++;
            return inner.HandleAsync(context, token);
        }
    }
}
