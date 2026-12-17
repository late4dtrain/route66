using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaEndpointTests
{
    [Theory]
    [AutoData]
    public async Task TwoEndpointsShareAnEventWithoutSharingStepsOrRecovery(Guid id)
    {
        await using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenIndependentWorkflows())
            .When(_ => scenario.WhenBothEndpointsReceiveTheEventAndOnlyOneContinues())
            .Then(_ => scenario.ThenEachWorkflowHasItsOwnHistory())
            .And(_ => scenario.AndAChangedEndpointCannotInheritThatState())
            .BDDfy();
    }

    [Theory]
    [InlineData("missing-role")]
    [InlineData("missing-name")]
    [InlineData("command")]
    [InlineData("different-endpoint")]
    [InlineData("late")]
    public void OneStorageNameAndOneEndpointAreRequiredForAllLifecycleRoles(string invalid)
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:orders");
            routes.RegisterEndpoint("board", invalid == "missing-role" ? [typeof(Open)] : [typeof(Open), typeof(Paid)]);
            routes.UseSagas(options =>
            {
                options.UseInMemoryStore();
                var mapping = options.Add<Board, State>();
                if (invalid != "missing-name") mapping.Named("order-board");
                if (invalid == "late") mapping.StartsWith<Open>(_ => "order");
                mapping.Endpoint("board");
                if (invalid == "different-endpoint") mapping.Endpoint("other");
                if (invalid == "command") mapping.StartsWith<Create>(_ => "order");
                mapping.StartsWith<Open>(_ => "order").ContinuesWith<Paid>(_ => "order");
            });
        }));
    }

    private sealed record Open : IEvent;
    private sealed record Paid : IEvent;
    private sealed record Create : ICommand;

    private sealed class State
    {
        public string? Endpoint { get; set; }
        public string? Subject { get; set; }
        public int Steps { get; set; }
    }

    private abstract class Workflow : IStartSagaHandler<State, Open>, IContinueSagaHandler<State, Paid>
    {
        public Task HandleAsync(ISagaContext<State, Open> context, CancellationToken token)
        {
            var metadata = ((IMessageMetadataContext)context).Metadata;
            context.State.Endpoint = metadata.Endpoint;
            context.State.Subject = metadata.Event.Subject;
            context.State.Steps++;
            return Task.CompletedTask;
        }

        public Task HandleAsync(ISagaContext<State, Paid> context, CancellationToken token)
        {
            context.State.Steps++;
            return Task.CompletedTask;
        }
    }

    private sealed class Board : Workflow, IStartSagaHandler<State, Create>
    {
        public Task HandleAsync(ISagaContext<State, Create> context, CancellationToken token) => Task.CompletedTask;
    }

    private sealed class Notifications : Workflow { }

    private sealed class Scenario(Guid id) : IAsyncDisposable
    {
        private readonly InMemorySagaStateStore _store = new();
        private ServiceProvider _app = null!;

        private ServiceProvider Build(string board)
        {
            var services = new ServiceCollection();
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:orders");
                routes.UseDirect(direct => direct.Publish<Open>());
                routes.UseSagas(options =>
                {
                    options.UseStore(_store);
                    options.Add<Board, State>().Named("order-board").Endpoint(board)
                        .StartsWith<Open>(_ => "order").ContinuesWith<Paid>(_ => "order");
                    options.Add<Notifications, State>().Named("order-notifications").Endpoint("notifications")
                        .StartsWith<Open>(_ => "order").ContinuesWith<Paid>(_ => "order");
                });
                routes.RegisterEndpoint(board, [typeof(Open), typeof(Paid)]);
                routes.RegisterEndpoint("notifications", [typeof(Open), typeof(Paid)]);
            });
            return services.BuildServiceProvider(validateScopes: true);
        }

        private static ReceivedMessageProcessor Receiver(ServiceProvider provider, string name) =>
            new(new Dictionary<string, Type> { ["open"] = typeof(Open), ["paid"] = typeof(Paid) },
                new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>(),
                null, null, null, null, [typeof(Open), typeof(Paid)], provider.GetEventEndpoint(name));

        private MessageEnvelope Message(string type) =>
            new(id + type, "urn:sender", type, DateTimeOffset.UnixEpoch, "application/json", "conversation",
                null, "{}"u8.ToArray())
            { Event = new EventMetadata(DateTimeOffset.UnixEpoch, "orders") };

        public async Task GivenIndependentWorkflows()
        {
            _app = Build("board");
            using var scope = _app.CreateScope();
            var handlers = scope.ServiceProvider;
            handlers.GetServices<IEventHandler<Open>>().ShouldBeEmpty();
            handlers.GetServices<IDuplicateRecovery<Open>>().ShouldBeEmpty();
            handlers.GetKeyedServices<IDuplicateRecovery<Open>>("board").ShouldHaveSingleItem();
            handlers.GetKeyedServices<IDuplicateRecovery<Open>>("notifications").ShouldHaveSingleItem();
            await _app.GetRequiredService<IEventRouter>().PublishAsync(new Open());
            (await _store.FindAsync("order-board", "order")).ShouldBeNull();
            (await _store.FindAsync("order-notifications", "order")).ShouldBeNull();
        }

        public async Task WhenBothEndpointsReceiveTheEventAndOnlyOneContinues()
        {
            var board = Receiver(_app, "board");
            var notifications = Receiver(_app, "notifications");
            var message = Message("open");
            var results = await Task.WhenAll(board.ProcessAsync(message), notifications.ProcessAsync(message));
            results.All(r => r.IsHandled).ShouldBeTrue();
            await using var replica = Build("board");
            (await Receiver(replica, "board").ReplayAsync(message)).IsHandled.ShouldBeTrue();
            (await board.ProcessAsync(Message("paid"))).IsHandled.ShouldBeTrue();
        }

        public async Task ThenEachWorkflowHasItsOwnHistory()
        {
            var board = (await _store.FindAsync("order-board", "order")).ShouldNotBeNull();
            var notifications = (await _store.FindAsync("order-notifications", "order")).ShouldNotBeNull();
            var first = JsonSerializer.Deserialize<State>(board.State!)!;
            var second = JsonSerializer.Deserialize<State>(notifications.State!)!;
            first.Steps.ShouldBe(2);
            second.Steps.ShouldBe(1);
            first.Endpoint.ShouldBe("board");
            second.Endpoint.ShouldBe("notifications");
            first.Subject.ShouldBe("orders");
            SagaHistory.Read(board).MessageIds.First().ShouldNotBe(SagaHistory.Read(notifications).MessageIds.Single());
        }

        public async Task AndAChangedEndpointCannotInheritThatState()
        {
            var saved = await _store.FindAsync("order-board", "order");
            await using var other = Build("another-board");
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Receiver(other, "another-board").ProcessAsync(Message("paid")));
            (await _store.FindAsync("order-board", "order")).ShouldBeEquivalentTo(saved);
        }

        public ValueTask DisposeAsync() => _app?.DisposeAsync() ?? default;
    }
}
