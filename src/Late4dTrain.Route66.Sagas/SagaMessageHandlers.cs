using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.Sagas;

// A saga takes part in dispatch as an ordinary handler of each message it maps, so it works for messages dispatched
// in-process and received from brokers alike.
internal class SagaCommandHandler<TSaga, TState, TCommand> : ICommandHandler<TCommand>
    where TSaga : class
    where TState : class, new()
    where TCommand : ICommand
{
    private readonly TSaga _saga;
    private readonly SagaDefinition<TSaga, TState> _definition;
    private readonly ISagaStateStore _store;
    private readonly IRouter _router;
    private readonly SagaSettings _settings;
    private readonly ILogger _logger;

    public SagaCommandHandler(TSaga saga, SagaDefinition<TSaga, TState> definition, ISagaStateStore store, IRouter router, SagaSettings settings, ILoggerFactory? loggerFactory = null)
    {
        _saga = saga;
        _definition = definition;
        _store = store;
        _router = router;
        _settings = settings;
        _logger = loggerFactory?.CreateLogger(SagaRunner.LoggerCategory) ?? (ILogger)NullLogger.Instance;
    }

    public Task HandleAsync(IMessageContext<TCommand> context, CancellationToken cancellationToken = default)
    {
        return SagaRunner.RunAsync(_saga, _definition, _store, _router, _settings, _logger, context, cancellationToken);
    }
}

internal class SagaEventHandler<TSaga, TState, TEvent> : IEventHandler<TEvent>
    where TSaga : class
    where TState : class, new()
    where TEvent : IEvent
{
    private readonly TSaga _saga;
    private readonly SagaDefinition<TSaga, TState> _definition;
    private readonly ISagaStateStore _store;
    private readonly IRouter _router;
    private readonly SagaSettings _settings;
    private readonly ILogger _logger;

    public SagaEventHandler(TSaga saga, SagaDefinition<TSaga, TState> definition, ISagaStateStore store, IRouter router, SagaSettings settings, ILoggerFactory? loggerFactory = null)
    {
        _saga = saga;
        _definition = definition;
        _store = store;
        _router = router;
        _settings = settings;
        _logger = loggerFactory?.CreateLogger(SagaRunner.LoggerCategory) ?? (ILogger)NullLogger.Instance;
    }

    public Task HandleAsync(IMessageContext<TEvent> context, CancellationToken cancellationToken = default)
    {
        return SagaRunner.RunAsync(_saga, _definition, _store, _router, _settings, _logger, context, cancellationToken);
    }
}
