using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Execution;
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
    private delegate Task Runner(HandlerRunner runner, Func<Task<object>> read, MessageMetadata metadata, CancellationToken token,
        Func<Task<bool>>? checkSagaCache);

    private static readonly ConcurrentDictionary<Type, Runner> RunnersByType = new();

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;
    private readonly Func<Type, RecoverabilityPolicy?>? _policyFor;
    private readonly HandlerRecovery? _recovery;

    private ReceiptSelection? _receipts;

    internal ReceiptMode ReceiptsFor(Type contract, IServiceProvider? services = null)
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
        where TCommand : ICommand => RunCommandHandlerAsync<TCommand>(() => new ValueTask<TCommand>(command), metadata, cancellationToken, null);

    private Task RunCommandHandlerAsync<TCommand>(Func<ValueTask<TCommand>> read, MessageMetadata metadata, CancellationToken cancellationToken,
        Func<Task<bool>>? checkSagaCache)
        where TCommand : ICommand
    {
        return ExecuteAsync(typeof(TCommand), "command", metadata, cancellationToken, async (services, delivery, mode) =>
        {
            var handler = services.GetRequiredService<ICommandHandler<TCommand>>();
            if (handler is IIndependentHandler && await IsSagaDuplicateAsync(services, mode, metadata, checkSagaCache, cancellationToken))
            {
                await RecoverAsync<TCommand>(services, delivery, cancellationToken);
                return;
            }

            if (handler is IIndependentHandler || mode == ReceiptMode.ReserveInbox)
            {
                await InvokeAsync(await read());
            }
            else if (!await InvokeOrdinaryAsync(services, mode, metadata, read, InvokeAsync, cancellationToken))
            {
                await RecoverAsync<TCommand>(services, delivery, cancellationToken);
            }

            Task InvokeAsync(TCommand command)
            {
                var context = new MessageContext<TCommand>(command, metadata, services.GetRequiredService<IRoute66Router>());
                cancellationToken.ThrowIfCancellationRequested();
                return handler.HandleAsync(context, cancellationToken);
            }
        });
    }

    // One event attempt runs the entire subscriber list in a shared scope.
    public Task RunEventHandlersAsync<TEvent>(TEvent @event, MessageMetadata metadata, CancellationToken cancellationToken = default)
        where TEvent : IEvent => RunEventHandlersAsync<TEvent>(() => new ValueTask<TEvent>(@event), metadata, cancellationToken, null);

    private Task RunEventHandlersAsync<TEvent>(Func<ValueTask<TEvent>> read, MessageMetadata metadata, CancellationToken cancellationToken,
        Func<Task<bool>>? checkSagaCache)
        where TEvent : IEvent
    {
        return ExecuteAsync(typeof(TEvent), "event", metadata, cancellationToken, async (services, delivery, mode) =>
        {
            var handlers = services.GetServices<IEventHandler<TEvent>>().ToArray();
            var sagaOnly = handlers.Length != 0 && handlers.All(handler => handler is IIndependentHandler);
            if (sagaOnly && await IsSagaDuplicateAsync(services, mode, metadata, checkSagaCache, cancellationToken))
            {
                await RecoverAsync<TEvent>(services, delivery, cancellationToken);
                return;
            }

            if (handlers.Length == 0)
            {
                // Still validate the payload, without reserving a receipt for an empty group.
                await read();
                return;
            }

            if (sagaOnly)
            {
                await InvokeAsync(await read());
            }
            else if (!await InvokeOrdinaryAsync(services, mode, metadata, read, InvokeAsync, cancellationToken))
            {
                await RecoverAsync<TEvent>(services, delivery, cancellationToken);
            }

            async Task InvokeAsync(TEvent message)
            {
                var context = new MessageContext<TEvent>(message, metadata, services.GetRequiredService<IRoute66Router>());
                foreach (var handler in handlers)
                {
                    using var independent = handler is IIndependentHandler ? OutgoingCaptureScope.Suppress() : null;
                    cancellationToken.ThrowIfCancellationRequested();
                    await handler.HandleAsync(context, cancellationToken);
                }
            }
        });
    }

    private static async Task<bool> IsSagaDuplicateAsync(IServiceProvider services, ReceiptMode mode, MessageMetadata metadata,
        Func<Task<bool>>? checkSagaCache, CancellationToken token)
    {
        if (checkSagaCache is not null && await checkSagaCache())
        {
            return true;
        }

        // A previous deployment may have had an ordinary subscriber or decorator
        // and therefore written a receipt instead of a cache entry.
        var lookup = mode switch
        {
            ReceiptMode.InboxWithSaga => services.GetRequiredService<IHandlerInbox>() as IHandlerReceiptLookup,
            ReceiptMode.OutboxWithSaga => services.GetRequiredService<IHandlerOutbox>() as IHandlerReceiptLookup,
            _ => null
        };
        return lookup is not null && await lookup.WasCommittedAsync(metadata, token);
    }

    private static async Task RecoverAsync<TMessage>(IServiceProvider services, DeliveryInfo delivery, CancellationToken token) where TMessage : IMessage
    {
        // A receipt proves this delivery finished. A replacement saga may now
        // occupy the same key, so never replay lifecycle operations here.
        foreach (var recovery in services.GetServices<IDuplicateRecovery<TMessage>>())
        {
            await recovery.RecoverAsync(delivery, token);
        }
    }

    // Both stores run the callback once for a fresh delivery and omit it only for
    // a committed receipt. A thrown exception escapes to the normal retry pipeline.
    private static async Task<bool> InvokeOrdinaryAsync<TMessage>(IServiceProvider services, ReceiptMode mode,
        MessageMetadata metadata, Func<ValueTask<TMessage>> read, Func<TMessage, Task> handle, CancellationToken token)
    {
        var inbox = mode is ReceiptMode.CheckInboxHandlers or ReceiptMode.InboxWithSaga
            ? services.GetRequiredService<IHandlerInbox>() : null;
        var outbox = inbox is null ? services.GetService<IHandlerOutbox>() : null;
        if (inbox is null && outbox is null)
        {
            await handle(await read());
            return true;
        }

        Task<TMessage>? body = null;
        if (metadata.IsBrokerDelivery && mode is ReceiptMode.InboxWithSaga or ReceiptMode.OutboxWithSaga)
        {
            // Older inbox/outbox packages may expose only the saga-only lookup.
            var lookup = inbox as IHandlerReceiptLookup ?? outbox as IHandlerReceiptLookup;
            var duplicate = lookup is IHandlerReceiptProbe probe
                ? await probe.IsDuplicateAsync(typeof(TMessage), metadata, token)
                : lookup is not null && await lookup.WasCommittedAsync(metadata, token);
            if (duplicate)
            {
                return false;
            }

            // The serializer may need the same connection pool as the store.
            // Finish reading before the atomic reservation, which still decides who handles the delivery.
            body = read().AsTask();
            try
            {
                await body;
            }
            catch (DeadLetterMessageException)
            {
                // A competing replica may commit during the read. Re-throw the saved
                // error only if we actually acquire the reservation for a fresh delivery.
            }
        }

        var invoked = false;
        if (inbox is not null)
        {
            await inbox.ExecuteAsync(typeof(TMessage), metadata, InvokeAsync, token);
        }
        else
        {
            await outbox!.ExecuteAsync(typeof(TMessage), metadata, InvokeAsync, token);
        }

        return invoked;

        async Task InvokeAsync()
        {
            invoked = true;
            await handle(body is null ? await read() : await body);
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
        Func<IServiceProvider, DeliveryInfo, ReceiptMode, Task> handle)
    {
        using var independent = OutgoingCaptureScope.Suppress();
        var policy = _policyFor?.Invoke(contract);
        var retry = policy is { Enabled: true };
        var delivery = new DeliveryInfo(contract, kind switch
        {
            "command" => HandlerOperation.Command,
            "event" => HandlerOperation.Event,
            _ => HandlerOperation.Query
        }, metadata);
        var retries = 0;
        while (true)
        {
            if (retry)
            {
                token.ThrowIfCancellationRequested();
            }

            var scope = _scopeFactory.CreateAsyncScope();
            Exception? failure = null;
            try
            {
                using var messageScope = MessageScope.BeginHandlerAttempt(delivery);
                using var telemetry = new MessageHandlingTelemetry(_logger, _metrics, contract, kind, metadata);
                try
                {
                    var mode = kind == "query" ? ReceiptMode.None : ReceiptsFor(contract, scope.ServiceProvider);
                    // Direct can publish a contract that also implements ICommand.
                    // Check its subscribers before reserving an event receipt.
                    if (kind == "event" && mode == ReceiptMode.ReserveInbox)
                    {
                        mode = ReceiptMode.CheckInboxHandlers;
                    }

                    if (mode == ReceiptMode.ReserveInbox)
                    {
                        var inbox = scope.ServiceProvider.GetRequiredService<IHandlerInbox>();
                        await inbox.ExecuteAsync(contract, metadata, () => handle(scope.ServiceProvider, delivery, mode), token);
                    }
                    else
                    {
                        await handle(scope.ServiceProvider, delivery, mode);
                    }
                }
                catch (Exception exception)
                {
                    failure = exception;
                    telemetry.Failed(exception);
                    if (!retry || exception is OperationCanceledException or DeadLetterMessageException || token.IsCancellationRequested)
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
        return RunAsync(message.GetType(), () => Task.FromResult(message), metadata, cancellationToken);
    }

    // A broker route selects the handler contract even when the serializer returns a derived object.
    internal Task RunAsync(Type messageType, Func<Task<object>> read, MessageMetadata metadata, CancellationToken cancellationToken,
        Func<Task<bool>>? checkSagaCache = null)
    {
        var run = RunnersByType.GetOrAdd(messageType, CreateRunner);

        return run(this, read, metadata, cancellationToken, checkSagaCache);
    }

    private static Runner CreateRunner(Type messageType)
    {
        var runnerName = typeof(ICommand).IsAssignableFrom(messageType) ? nameof(RunCommand)
            : typeof(IEvent).IsAssignableFrom(messageType) ? nameof(RunEvent)
            : throw new InvalidOperationException($"{messageType.FullName} is neither a command nor an event, so it has no handlers to run.");

        return (Runner)typeof(HandlerRunner)
            .GetMethod(runnerName, BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(messageType)
            .CreateDelegate(typeof(Runner));
    }

    private static Task RunCommand<TCommand>(HandlerRunner runner, Func<Task<object>> read, MessageMetadata metadata, CancellationToken cancellationToken,
        Func<Task<bool>>? checkSagaCache)
        where TCommand : ICommand
    {
        return runner.RunCommandHandlerAsync<TCommand>(async () => (TCommand)await read(), metadata, cancellationToken, checkSagaCache);
    }

    private static Task RunEvent<TEvent>(HandlerRunner runner, Func<Task<object>> read, MessageMetadata metadata, CancellationToken cancellationToken,
        Func<Task<bool>>? checkSagaCache)
        where TEvent : IEvent
    {
        return runner.RunEventHandlersAsync<TEvent>(async () => (TEvent)await read(), metadata, cancellationToken, checkSagaCache);
    }
}
