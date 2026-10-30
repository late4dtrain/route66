using System.Collections.Concurrent;
using System.Reflection;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Logging;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.Handling;

// Runs the handlers for one message: in a new DI scope, inside the message's scope and logging scope, each handed a
// context. The in-process transports and messages received from brokers both go through here, so handlers behave the
// same whichever way their message arrived.
public class HandlerRunner
{
    private static readonly ConcurrentDictionary<Type, Func<HandlerRunner, object, MessageMetadata, CancellationToken, Task>> RunnersByType = new();

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger _logger;

    public HandlerRunner(IServiceScopeFactory scopeFactory, ILogger<HandlerRunner>? logger = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger ?? (ILogger)NullLogger.Instance;
    }

    public async Task RunCommandHandlerAsync<TCommand>(TCommand command, MessageMetadata metadata, CancellationToken cancellationToken = default)
        where TCommand : ICommand
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        using var messageScope = MessageScope.BeginHandling(metadata);
        using var log = new MessageHandlingLog(_logger, typeof(TCommand), metadata);
        var handler = scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand>>();
        var context = new MessageContext<TCommand>(command, metadata, scope.ServiceProvider.GetRequiredService<IRouter>());

        await handler.HandleAsync(context, cancellationToken);
        log.Handled();
    }

    // Every handler gets the same context: it is one message.
    public async Task RunEventHandlersAsync<TEvent>(TEvent @event, MessageMetadata metadata, CancellationToken cancellationToken = default)
        where TEvent : IEvent
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        using var messageScope = MessageScope.BeginHandling(metadata);
        using var log = new MessageHandlingLog(_logger, typeof(TEvent), metadata);
        var context = new MessageContext<TEvent>(@event, metadata, scope.ServiceProvider.GetRequiredService<IRouter>());

        foreach (var handler in scope.ServiceProvider.GetServices<IEventHandler<TEvent>>())
        {
            await handler.HandleAsync(context, cancellationToken);
        }

        log.Handled();
    }

    public async Task<TResult> RunQueryHandlerAsync<TQuery, TResult>(TQuery query, MessageMetadata metadata, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResult>
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        using var messageScope = MessageScope.BeginHandling(metadata);
        using var log = new MessageHandlingLog(_logger, typeof(TQuery), metadata);
        var handler = scope.ServiceProvider.GetRequiredService<IQueryHandler<TQuery, TResult>>();
        var context = new QueryContext<TQuery>(query, metadata, scope.ServiceProvider.GetRequiredService<IQueryRouter>());

        var result = await handler.HandleAsync(context, cancellationToken);
        log.Handled();

        return result;
    }

    // For a message whose type is only known at run time, such as one received from a broker: a command goes to its
    // handler, an event to all of its handlers.
    public Task RunAsync(object message, MessageMetadata metadata, CancellationToken cancellationToken = default)
    {
        var run = RunnersByType.GetOrAdd(message.GetType(), CreateRunner);

        return run(this, message, metadata, cancellationToken);
    }

    private static Func<HandlerRunner, object, MessageMetadata, CancellationToken, Task> CreateRunner(Type messageType)
    {
        var runnerName = typeof(ICommand).IsAssignableFrom(messageType) ? nameof(RunCommand)
            : typeof(IEvent).IsAssignableFrom(messageType) ? nameof(RunEvent)
            : throw new InvalidOperationException($"{messageType.FullName} is neither a command nor an event, so it has no handlers to run.");

        return (Func<HandlerRunner, object, MessageMetadata, CancellationToken, Task>)typeof(HandlerRunner)
            .GetMethod(runnerName, BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(messageType)
            .CreateDelegate(typeof(Func<HandlerRunner, object, MessageMetadata, CancellationToken, Task>));
    }

    private static Task RunCommand<TCommand>(HandlerRunner runner, object message, MessageMetadata metadata, CancellationToken cancellationToken)
        where TCommand : ICommand
    {
        return runner.RunCommandHandlerAsync((TCommand)message, metadata, cancellationToken);
    }

    private static Task RunEvent<TEvent>(HandlerRunner runner, object message, MessageMetadata metadata, CancellationToken cancellationToken)
        where TEvent : IEvent
    {
        return runner.RunEventHandlersAsync((TEvent)message, metadata, cancellationToken);
    }
}
