using System.Reflection;
using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaOutgoingMessageTests
{
    [Theory]
    [InlineAutoData(Operation.Send)]
    [InlineAutoData(Operation.Publish)]
    public async Task ACancelledOutgoingCallStopsTheStepBeforeSaving(Operation operation, Guid key)
    {
        await using var scenario = new Scenario();
        this.Given(_ => scenario.GivenOnlyTheOutgoingTokenIsCancelled())
            .When(_ => scenario.WhenTheStepRuns(key, operation))
            .Then(_ => scenario.ThenTheOutgoingCallWasCancelled())
            .And(_ => scenario.ThenNothingWasSavedOrDelivered(key))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(Operation.Send)]
    [InlineAutoData(Operation.Publish)]
    public async Task AMissingRouteFailsBeforeSavingAndLeavesTheKeyUsable(Operation operation, Guid key)
    {
        await using var scenario = new Scenario();
        this.Given(_ => scenario.GivenOnlyTheOtherOperationIsRouted(operation))
            .When(_ => scenario.WhenTheStepRuns(key, operation))
            .Then(_ => scenario.ThenTheOutgoingCallReportedTheMissingRoute(operation))
            .And(_ => scenario.ThenNothingWasSavedOrDelivered(key))
            .And(_ => scenario.ThenTheRoutedOperationSucceedsForTheSameKey(key, operation))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(Operation.Send)]
    [InlineAutoData(Operation.Publish)]
    public async Task ACustomRouterNeedsACatalogOnlyWhenTheSagaBuffersAMessage(Operation operation, Guid key)
    {
        await using var scenario = new Scenario();
        this.Given(_ => scenario.GivenAStateOnlyStepWithACustomRouter(key))
            .When(_ => scenario.WhenTheStepRuns(key, operation))
            .Then(_ => scenario.ThenTheMissingCatalogWasReportedBeforeBuffering())
            .And(_ => scenario.ThenTheStoredRecordIsUnchanged(key))
            .And(_ => scenario.ThenAnotherStateOnlyStepCanCommit(key))
            .BDDfy();
    }

    public enum Operation { Send, Publish }
    private sealed record Start(Guid Key, Operation? Operation = null) : ICommand;
    private sealed record Output : ICommand, IEvent;
    private sealed class State
    {
        public int Steps { get; set; }
    }

    public class RouterWithoutCatalog : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new NotSupportedException($"Unexpected call to {targetMethod?.Name}.");
    }

    private sealed class Scenario : IAsyncDisposable, IStartSagaHandler<State, Start>,
        ICommandHandler<Output>, IEventHandler<Output>
    {
        private readonly InMemorySagaStateStore _store = new();
        private ServiceProvider _provider = null!;
        private ICommandRouter Router => _provider.GetRequiredService<ICommandRouter>();
        private CancellationToken _outgoingToken;
        private StoredSagaState _before = null!;
        private Exception? _failure;
        private bool _buffered;
        private int _deliveries;

        public void GivenOnlyTheOutgoingTokenIsCancelled()
        {
            _outgoingToken = new CancellationToken(canceled: true);
            Build();
        }

        public void GivenOnlyTheOtherOperationIsRouted(Operation missing) => Build(missing);

        public async Task GivenAStateOnlyStepWithACustomRouter(Guid key)
        {
            Build(sagaRouter: DispatchProxy.Create<IRoute66Router, RouterWithoutCatalog>());
            await Router.SendAsync(new Start(key));
            _before = (await _store.FindAsync("test", key.ToString())).ShouldNotBeNull();
            JsonSerializer.Deserialize<State>(_before.State!)!.Steps.ShouldBe(1);
        }

        private void Build(Operation? missing = null, IRoute66Router? sagaRouter = null)
        {
            var services = new ServiceCollection();
            services.AddSingleton(this);
            services.AddSingleton<ICommandHandler<Output>>(this);
            services.AddSingleton<IEventHandler<Output>>(this);
            services.AddRoute66(routes =>
            {
                routes.UseDirect(direct =>
                {
                    direct.Send<Start>();
                    if (missing != Operation.Send)
                    {
                        direct.Send<Output>();
                    }
                    if (missing != Operation.Publish)
                    {
                        direct.Publish<Output>();
                    }
                });
                routes.UseSagas(sagas =>
                {
                    sagas.UseStore(_store);
                    sagas.Add<Scenario, State>().Named("test").StartsWith<Start>(m => m.Key);
                });
            });
            if (sagaRouter is not null)
            {
                // Keep the incoming ICommandRouter on Direct and replace only the saga's outgoing router.
                services.AddSingleton(sagaRouter);
            }
            _provider = services.BuildServiceProvider(validateScopes: true);
        }

        public async Task WhenTheStepRuns(Guid key, Operation operation) =>
            _failure = await Record.ExceptionAsync(() => Router.SendAsync(new Start(key, operation)));

        public void ThenTheOutgoingCallWasCancelled() =>
            _failure.ShouldBeOfType<OperationCanceledException>().CancellationToken.ShouldBe(_outgoingToken);

        public void ThenTheOutgoingCallReportedTheMissingRoute(Operation operation)
        {
            var kind = operation == Operation.Send ? "command" : "event";
            _failure.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe($"No route found for {kind} type {typeof(Output).FullName}");
        }

        public async Task ThenNothingWasSavedOrDelivered(Guid key)
        {
            _buffered.ShouldBeFalse();
            (await _store.FindAsync("test", key.ToString())).ShouldBeNull();
            _deliveries.ShouldBe(0);
        }

        public async Task ThenTheRoutedOperationSucceedsForTheSameKey(Guid key, Operation missing)
        {
            await Router.SendAsync(new Start(key, missing == Operation.Send ? Operation.Publish : Operation.Send));
            _deliveries.ShouldBe(1);
            (await _store.FindAsync("test", key.ToString())).ShouldNotBeNull().UnsentMessages.ShouldBeNull();
        }

        public void ThenTheMissingCatalogWasReportedBeforeBuffering()
        {
            _failure.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain(nameof(IOutgoingRouteCatalog));
            _buffered.ShouldBeFalse();
            _deliveries.ShouldBe(0);
        }

        public async Task ThenTheStoredRecordIsUnchanged(Guid key) =>
            (await _store.FindAsync("test", key.ToString())).ShouldBeEquivalentTo(_before);

        public async Task ThenAnotherStateOnlyStepCanCommit(Guid key)
        {
            await Router.SendAsync(new Start(key));
            var saved = (await _store.FindAsync("test", key.ToString())).ShouldNotBeNull();
            JsonSerializer.Deserialize<State>(saved.State!)!.Steps.ShouldBe(2);
            saved.UnsentMessages.ShouldBeNull();
        }

        public async Task HandleAsync(ISagaContext<State, Start> context, CancellationToken token)
        {
            context.State.Steps++;
            if (context.Message.Operation is null)
            {
                return;
            }

            if (context.Message.Operation == Operation.Send)
            {
                await context.SendAsync(new Output(), _outgoingToken);
            }
            else
            {
                await context.PublishAsync(new Output(), _outgoingToken);
            }
            _buffered = true;
        }

        public Task HandleAsync(IMessageContext<Output> context, CancellationToken token)
        {
            _deliveries++;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => _provider?.DisposeAsync() ?? default;
    }
}
