using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Logging;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recoverability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.Handling;

// Runs the handlers for one message: in a new DI scope, inside the message's scope, logging scope and span, each handed a
// context. The Direct transports and messages received from brokers both go through here, so handlers behave the
// same whichever way their message arrived.
public class HandlerRunner
{
    private static readonly ConcurrentDictionary<Type, Func<HandlerRunner, object, MessageMetadata, CancellationToken, Task>> RunnersByType = new();

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;
    private readonly Func<Type, RecoverabilityPolicy?>? _policyFor;
    private readonly HandlerRecovery? _recovery;

    private ReceiptSelection? _receipts;

    // A receiver with a handled-message cache needs the same decision before it opens the handler scope.
    internal bool BypassesHandledMessageCache(Type contract) => ReceiptsFor(contract) != ReceiptMode.None;

    private ReceiptMode ReceiptsFor(Type contract, IServiceProvider? services = null)
    {
        if (_receipts is null)
        {
            services ??= _scopeFactory as IServiceProvider;
            using var scope = services is null ? _scopeFactory.CreateScope() : null;
            _receipts = (services ?? scope!.ServiceProvider).GetService<ReceiptSelection>() ?? NoReceipts;
        }

        return _receipts(contract);
    }

    private static ReceiptMode NoReceipts(Type contract) => ReceiptMode.None;

    public HandlerRunner(IServiceScopeFactory scopeFactory, ILogger<HandlerRunner>? logger = null, Route66Metrics? metrics = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _metrics = metrics ?? Route66Metrics.Shared;
    }

    // Select once per dispatch using the handler contract. A null result disables local retries.
    public HandlerRunner(IServiceScopeFactory scopeFactory, ILogger<HandlerRunner>? logger, Route66Metrics? metrics,
        Func<Type, RecoverabilityPolicy?> policyFor, TimeProvider? timeProvider = null)
        : this(scopeFactory, logger, metrics)
    {
        _policyFor = policyFor ?? throw new ArgumentNullException(nameof(policyFor));
        _recovery = new HandlerRecovery(timeProvider ?? TimeProvider.System, _logger, _metrics);
    }

    public Task RunCommandHandlerAsync<TCommand>(TCommand command, MessageMetadata metadata, CancellationToken cancellationToken = default)
        where TCommand : ICommand
    {
        return ExecuteAsync(typeof(TCommand), "command", metadata, cancellationToken, async (services, attempts, mode) =>
        {
            var handler = services.GetRequiredService<ICommandHandler<TCommand>>();
            var context = new MessageContext<TCommand>(command, metadata, services.GetRequiredService<IRoute66Router>())
            {
                Attempts = attempts
            };
            if (handler is IManagesOwnOutbox || mode == ReceiptMode.ReserveInbox)
            {
                await handler.HandleAsync(context, cancellationToken);
                return;
            }

            var invoked = await InvokeOrdinaryAsync(services, mode, typeof(TCommand), metadata,
                () => handler.HandleAsync(context, cancellationToken), cancellationToken);
            if (!invoked && services.GetService<ISagaMessageRecovery<TCommand>>() is { } recovery)
            {
                await recovery.RetryPendingAsync(context, cancellationToken);
            }
        });
    }

    // One event attempt runs the entire subscriber list in a shared scope.
    public Task RunEventHandlersAsync<TEvent>(TEvent @event, MessageMetadata metadata, CancellationToken cancellationToken = default)
        where TEvent : IEvent
    {
        return ExecuteAsync(typeof(TEvent), "event", metadata, cancellationToken, async (services, attempts, mode) =>
        {
            var context = new MessageContext<TEvent>(@event, metadata, services.GetRequiredService<IRoute66Router>())
            {
                Attempts = attempts
            };
            var handlers = services.GetServices<IEventHandler<TEvent>>().ToArray();
            if (mode == ReceiptMode.ReserveInbox || !handlers.Any(handler => handler is not IManagesOwnOutbox))
            {
                await InvokeAsync(handlers);
                return;
            }

            var invoked = await InvokeOrdinaryAsync(services, mode, typeof(TEvent), metadata,
                () => InvokeAsync(handlers), cancellationToken);

            // Only a committed duplicate skips the callback. The saga must still see
            // the delivery to drain pending sends before consulting its own history.
            if (!invoked)
            {
                await InvokeAsync(handlers.Where(handler => handler is IManagesOwnOutbox));

                // A decorated adapter looks ordinary. Retry only its already saved
                // work without invoking the decorator or bypassing it to run a step.
                foreach (var recovery in services.GetServices<ISagaMessageRecovery<TEvent>>())
                {
                    if (!handlers.Any(handler => handler.GetType() == recovery.AdapterType))
                    {
                        await recovery.RetryPendingAsync(context, cancellationToken);
                    }
                }
            }

            async Task InvokeAsync(IEnumerable<IEventHandler<TEvent>> subscribers)
            {
                foreach (var handler in subscribers)
                {
                    using var independent = handler is IManagesOwnOutbox ? OutboxScope.Enter(null) : null;
                    await handler.HandleAsync(context, cancellationToken);
                }
            }
        });
    }

    // Both stores run the callback once for a fresh delivery and omit it only for
    // a committed receipt. A thrown exception escapes to the normal retry pipeline.
    private static async Task<bool> InvokeOrdinaryAsync(IServiceProvider services, ReceiptMode mode, Type contract,
        MessageMetadata metadata, Func<Task> handle, CancellationToken token)
    {
        var invoked = false;
        if (mode == ReceiptMode.CheckInboxHandlers)
        {
            await services.GetRequiredService<IHandlerInbox>().ExecuteAsync(contract, metadata, InvokeAsync, token);
        }
        else if (services.GetService<IHandlerOutbox>() is { } outbox)
        {
            await outbox.ExecuteAsync(contract, metadata, InvokeAsync, token);
        }
        else
        {
            await handle();
            return true;
        }

        return invoked;

        Task InvokeAsync()
        {
            invoked = true;
            return handle();
        }
    }

    public async Task<TResult> RunQueryHandlerAsync<TQuery, TResult>(TQuery query, MessageMetadata metadata, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResult>
    {
        TResult result = default!;
        await ExecuteAsync(typeof(TQuery), "query", metadata, cancellationToken, async (services, _, _) =>
        {
            var handler = services.GetRequiredService<IQueryHandler<TQuery, TResult>>();
            var context = new QueryContext<TQuery>(query, metadata, services.GetRequiredService<IQueryRouter>());
            result = await handler.HandleAsync(context, cancellationToken);
        });
        return result;
    }

    private async Task ExecuteAsync(Type contract, string kind, MessageMetadata metadata, CancellationToken token,
        Func<IServiceProvider, HandlerAttempts?, ReceiptMode, Task> handle)
    {
        using var independent = OutboxScope.Enter(null);
        var policy = _policyFor?.Invoke(contract);
        var attempts = policy is { Enabled: true } ? new HandlerAttempts() : null;
        var retries = 0;
        while (true)
        {
            if (attempts is not null)
            {
                token.ThrowIfCancellationRequested();
            }

            var scope = _scopeFactory.CreateAsyncScope();
            Exception? failure = null;
            try
            {
                using var messageScope = MessageScope.BeginHandlerAttempt(metadata, attempts);
                using var telemetry = new MessageHandlingTelemetry(_logger, _metrics, contract, kind, metadata);
                try
                {
                    var mode = kind == "query" ? ReceiptMode.None : ReceiptsFor(contract, scope.ServiceProvider);
                    if (mode == ReceiptMode.ReserveInbox)
                    {
                        var inbox = scope.ServiceProvider.GetRequiredService<IHandlerInbox>();
                        await inbox.ExecuteAsync(contract, metadata, () => handle(scope.ServiceProvider, attempts, mode), token);
                    }
                    else
                    {
                        await handle(scope.ServiceProvider, attempts, mode);
                    }
                }
                catch (Exception exception)
                {
                    failure = exception;
                    telemetry.Failed(exception);
                    if (attempts is null || exception is OperationCanceledException or DeadLetterMessageException || token.IsCancellationRequested)
                    {
                        throw;
                    }
                }

                if (failure is null)
                {
                    telemetry.Handled();
                    return;
                }
            }
            finally
            {
                // Release scoped resources before waiting. A disposal failure must neither hide the
                // handler's decision nor cause a successful handler to run a second time locally.
                try
                {
                    await scope.DisposeAsync();
                }
                catch (Exception disposalError) when (failure is not null)
                {
                    CoreLog.HandlerScopeDisposalFailed(_logger, disposalError, metadata.MessageId);
                }
            }

            if (!await _recovery!.RetryAsync(policy!, contract, metadata, failure, retries, token))
            {
                ExceptionDispatchInfo.Capture(failure).Throw();
            }

            retries++;
        }
    }

    public Task RunAsync(object message, MessageMetadata metadata, CancellationToken cancellationToken = default)
    {
        return RunAsync(message.GetType(), message, metadata, cancellationToken);
    }

    // A broker route selects the handler contract even when the serializer returns a derived object.
    internal Task RunAsync(Type messageType, object message, MessageMetadata metadata, CancellationToken cancellationToken)
    {
        var run = RunnersByType.GetOrAdd(messageType, CreateRunner);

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
