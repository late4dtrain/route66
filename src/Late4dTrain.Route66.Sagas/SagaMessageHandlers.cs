using Late4dTrain.Route66.Execution;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.Sagas;

// A saga takes part in dispatch as an ordinary handler of each message it maps, so it works for messages dispatched
// Direct and received from brokers alike.
internal class SagaCommandHandler<TSaga, TState, TCommand> : ICommandHandler<TCommand>, IIndependentHandler
    where TSaga : class
    where TState : class, new()
    where TCommand : ICommand
{
    private readonly TSaga _saga;
    private readonly SagaDefinition<TSaga, TState> _definition;
    private readonly ISagaStateStore _store;
    private readonly IRoute66Router _router;
    private readonly SagaSettings _settings;
    private readonly ILogger _logger;
    private readonly SagaMetrics _metrics;

    public SagaCommandHandler(
        TSaga saga,
        SagaDefinition<TSaga, TState> definition,
        ISagaStateStore store,
        IRoute66Router router,
        SagaSettings settings,
        ILoggerFactory? loggerFactory = null,
        Route66Metrics? metrics = null)
    {
        _saga = saga;
        _definition = definition;
        _store = store;
        _router = router;
        _settings = settings;
        _logger = loggerFactory?.CreateLogger(SagaRunner.LoggerCategory) ?? (ILogger)NullLogger.Instance;
        _metrics = SagaMetrics.For(metrics ?? Route66Metrics.Shared);
    }

    public Task HandleAsync(IMessageContext<TCommand> context, CancellationToken cancellationToken = default)
    {
        return SagaRunner.RunAsync(_saga, _definition, _store, _router, _settings, _logger, _metrics, context, cancellationToken);
    }
}

internal class SagaEventHandler<TSaga, TState, TEvent> : IEventHandler<TEvent>, IIndependentHandler
    where TSaga : class
    where TState : class, new()
    where TEvent : IEvent
{
    private readonly TSaga _saga;
    private readonly SagaDefinition<TSaga, TState> _definition;
    private readonly ISagaStateStore _store;
    private readonly IRoute66Router _router;
    private readonly SagaSettings _settings;
    private readonly ILogger _logger;
    private readonly SagaMetrics _metrics;

    public SagaEventHandler(
        TSaga saga,
        SagaDefinition<TSaga, TState> definition,
        ISagaStateStore store,
        IRoute66Router router,
        SagaSettings settings,
        ILoggerFactory? loggerFactory = null,
        Route66Metrics? metrics = null)
    {
        _saga = saga;
        _definition = definition;
        _store = store;
        _router = router;
        _settings = settings;
        _logger = loggerFactory?.CreateLogger(SagaRunner.LoggerCategory) ?? (ILogger)NullLogger.Instance;
        _metrics = SagaMetrics.For(metrics ?? Route66Metrics.Shared);
    }

    public Task HandleAsync(IMessageContext<TEvent> context, CancellationToken cancellationToken = default)
    {
        return SagaRunner.RunAsync(_saga, _definition, _store, _router, _settings, _logger, _metrics, context, cancellationToken);
    }
}
