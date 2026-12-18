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
    private delegate Task Runner(HandlerRunner runner, object? direct, BrokerDelivery? broker, ExecutionPolicy? selection,
        MessageMetadata metadata, CancellationToken token);

    private static readonly ConcurrentDictionary<Type, Runner> RunnersByType = new();

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;
    private readonly Func<Type, RecoverabilityPolicy?>? _policyFor;
    private readonly HandlerRecovery? _recovery;
    private readonly ExecutionPolicySelector? _select;
    private readonly EndpointExecutionPolicySelector? _selectEndpoint;
    private readonly EndpointRetrySelector? _endpointRetry;

    public HandlerRunner(IServiceScopeFactory scopeFactory, ILogger<HandlerRunner>? logger = null, Route66Metrics? metrics = null,
        Func<Type, RecoverabilityPolicy?>? policyFor = null, TimeProvider? timeProvider = null, ExecutionPolicySelector? select = null)
        : this(scopeFactory, logger, metrics, policyFor, timeProvider, select,
            (scopeFactory as IServiceProvider)?.GetService<EndpointExecutionPolicySelector>(),
            (scopeFactory as IServiceProvider)?.GetService<EndpointRetrySelector>())
    { }

    public HandlerRunner(IServiceScopeFactory scopeFactory, ILogger<HandlerRunner>? logger, Route66Metrics? metrics,
        Func<Type, RecoverabilityPolicy?>? policyFor, TimeProvider? timeProvider, ExecutionPolicySelector? select,
        EndpointExecutionPolicySelector? selectEndpoint, EndpointRetrySelector? endpointRetry)
    {
        _scopeFactory = scopeFactory;
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _metrics = metrics ?? Route66Metrics.Shared;
        _policyFor = policyFor;
        if (select is null && scopeFactory is not IServiceProvider)
        {
            using var scope = scopeFactory.CreateScope();
            select = scope.ServiceProvider.GetService<ExecutionPolicySelector>();
            selectEndpoint ??= scope.ServiceProvider.GetService<EndpointExecutionPolicySelector>();
            endpointRetry ??= scope.ServiceProvider.GetService<EndpointRetrySelector>();
        }
        _selectEndpoint = selectEndpoint;
        _endpointRetry = endpointRetry;
        _select = select ?? (scopeFactory as IServiceProvider)?.GetService<ExecutionPolicySelector>();
        if (policyFor is not null || endpointRetry is not null)
        {
            _recovery = new HandlerRecovery(timeProvider ?? TimeProvider.System, _logger, _metrics);
        }
    }

    internal void ValidateHandlers(IEnumerable<Type> requiredEventTypes, string endpoint, string? key = null)
    {
        using var scope = _scopeFactory.CreateScope();
        var services = scope.ServiceProvider.GetService<IServiceProviderIsService>();
        foreach (var contract in requiredEventTypes)
        {
            var handler = typeof(IEventHandler<>).MakeGenericType(contract);
            var present = key is null ? services?.IsService(handler)
                : scope.ServiceProvider.GetService<IServiceProviderIsKeyedService>()?.IsKeyedService(handler, key);
            if (present != true)
            {
                throw new RequiredHandlerUnavailableException(contract, endpoint);
            }
        }
    }

    public Task RunCommandHandlerAsync<TCommand>(TCommand command, MessageMetadata metadata, CancellationToken cancellationToken = default)
        where TCommand : ICommand => RunCommandAsync(command, null, _select?.Invoke(typeof(TCommand)), metadata, cancellationToken);

    private Task RunCommandAsync<T>(T direct, BrokerDelivery? broker, ExecutionPolicy? selection, MessageMetadata metadata,
        CancellationToken token) where T : ICommand
    {
        return ExecuteAsync(typeof(T), HandlerOperation.Command, metadata, token, (services, delivery) =>
        {
            var handler = selection is { DeferCommandActivation: true, HasRecovery: false }
                ? null : services.GetRequiredService<ICommandHandler<T>>();

            return HandlerGroup.RunAsync<T>(services, delivery, selection, handler is IIndependentHandler,
                direct, broker, InvokeAsync, token, selection?.InspectCommandFactory == true ? InspectFactory : null);

            bool InspectFactory() => (handler = services.GetRequiredService<ICommandHandler<T>>()) is IIndependentHandler;

            async Task InvokeAsync(T message, CancellationToken invocationToken)
            {
                invocationToken.ThrowIfCancellationRequested();
                handler ??= services.GetRequiredService<ICommandHandler<T>>();
                var context = new MessageContext<T>(message, metadata, services.GetRequiredService<IRoute66Router>());
                invocationToken.ThrowIfCancellationRequested();
                try
                {
                    await handler.HandleAsync(context, invocationToken);
                }
                catch (Exception error) when (broker?.Metadata.CanDefer == true)
                {
                    broker.HandlerFailure = error;
                    throw;
                }
            }
        });
    }

    public Task RunEventHandlersAsync<TEvent>(TEvent @event, MessageMetadata metadata, CancellationToken cancellationToken = default)
        where TEvent : IEvent => RunEventAsync(@event, null, _select?.Invoke(typeof(TEvent)), metadata, cancellationToken);

    private Task RunEventAsync<T>(T direct, BrokerDelivery? broker, ExecutionPolicy? selection, MessageMetadata metadata,
        CancellationToken token) where T : IEvent
    {
        return ExecuteAsync(typeof(T), HandlerOperation.Event, metadata, token, (services, delivery) =>
        {
            if (broker?.IsFiltered == true)
                return HandlerGroup.RecoverFilteredAsync<T>(services, delivery, selection!, broker, token);
            IEventHandler<T>[] handlers;
            try
            {
                var resolved = metadata.Endpoint is { } key
                    ? services.GetKeyedServices<IEventHandler<T>>(key) : services.GetServices<IEventHandler<T>>();
                handlers = resolved as IEventHandler<T>[] ?? resolved.ToArray();
            }
            catch (Exception error) when (broker?.RequiresHandler == true && error is not OperationCanceledException)
            {
                return HandlerGroup.MissingHandlerAsync<T>(services, delivery, selection, token, error);
            }

            if (broker?.RequiresHandler == true && (handlers.Length == 0 || handlers.Any(handler => handler is null)))
            {
                return HandlerGroup.MissingHandlerAsync<T>(services, delivery, selection, token);
            }

            if (handlers.Length == 0 && broker is null) return Task.CompletedTask;

            // An empty optional group, like an independent group, can have an old receipt.
            // It may probe previous ownership but must never reserve a new delivery.
            var independent = selection is not null && handlers.All(handler => handler is IIndependentHandler);
            return HandlerGroup.RunAsync<T>(services, delivery, selection, independent, direct, broker, InvokeAsync, token);

            async Task InvokeAsync(T message, CancellationToken invocationToken)
            {
                if (handlers.Length == 0)
                {
                    broker!.MarkUnhandled();
                    return;
                }
                var context = new MessageContext<T>(message, metadata, services.GetRequiredService<IRoute66Router>());
                if (metadata.Endpoint is { } name)
                {
                    foreach (var observer in services.GetKeyedServices<IEventObserver<T>>(name))
                    {
                        invocationToken.ThrowIfCancellationRequested();
                        try
                        {
                            await observer.BeforeAsync(context, invocationToken);
                        }
                        catch (Exception error) when (broker?.Metadata.CanDefer == true)
                        {
                            broker.HandlerFailure = error;
                            throw;
                        }
                    }
                }
                foreach (var handler in handlers)
                {
                    using var isolation = handler is IIndependentHandler ? OutgoingCaptureScope.Suppress() : null;
                    invocationToken.ThrowIfCancellationRequested();
                    try
                    {
                        await handler.HandleAsync(context, invocationToken);
                    }
                    catch (Exception error) when (broker?.Metadata.CanDefer == true)
                    {
                        broker.HandlerFailure = error;
                        throw;
                    }
                }
            }
        });
    }

    public async Task<TResult> RunQueryHandlerAsync<TQuery, TResult>(TQuery query, MessageMetadata metadata, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResult>
    {
        TResult result = default!;
        await ExecuteAsync(typeof(TQuery), HandlerOperation.Query, metadata, cancellationToken, async (services, _) =>
        {
            var handler = services.GetRequiredService<IQueryHandler<TQuery, TResult>>();
            var context = new QueryContext<TQuery>(query, metadata, services.GetRequiredService<IQueryRouter>());
            cancellationToken.ThrowIfCancellationRequested();
            result = await handler.HandleAsync(context, cancellationToken);
        });
        return result;
    }

    private async Task ExecuteAsync(Type contract, HandlerOperation operation, MessageMetadata metadata, CancellationToken token,
        Func<IServiceProvider, DeliveryInfo, Task> handle)
    {
        if (!metadata.IsBrokerDelivery)
            MessageMetadata.ValidateIdentity(metadata.MessageId, metadata.CorrelationId, metadata.CausationId);
        using var independent = OutgoingCaptureScope.Suppress();
        var policy = (metadata.Endpoint is { } name ? _endpointRetry?.Invoke(name, contract) : null)
            ?? _policyFor?.Invoke(contract);
        var retry = policy is { Enabled: true };
        var delivery = new DeliveryInfo(contract, operation, metadata) { Metrics = _metrics };
        var kind = operation switch
        {
            HandlerOperation.Command => "command",
            HandlerOperation.Event => "event",
            _ => "query"
        };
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
                    await handle(scope.ServiceProvider, delivery);
                }
                catch (Exception exception)
                {
                    failure = exception;
                    telemetry.Failed(exception);
                    if (!retry || exception is OperationCanceledException or DeadLetterMessageException or RequiredHandlerUnavailableException
                        || (metadata.CanDefer && exception is DeferDeliveryException)
                        || token.IsCancellationRequested)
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
        var type = message.GetType();
        return RunnersByType.GetOrAdd(type, CreateRunner)(this, message, null, _select?.Invoke(type), metadata, cancellationToken);
    }

    private ExecutionPolicy? Select(BrokerDelivery broker) =>
        broker.Metadata.Endpoint is { } name && _selectEndpoint is not null
            ? _selectEndpoint(name, broker.Contract) : _select?.Invoke(broker.Contract);

    internal async Task RecoverFilteredAsync(BrokerDelivery broker)
    {
        var selection = Select(broker);
        if (selection is null || !selection.HasRecovery && !selection.ProbePreviousOwnership)
        {
            if (selection?.UseBrokerCache != false) broker.ConfirmedDuplicate = await broker.CheckCacheAsync();
            return;
        }
        broker.IsFiltered = true;
        await RunnersByType.GetOrAdd(broker.Contract, CreateRunner)(this, null, broker, selection, broker.Metadata, broker.Token);
    }

    internal async Task RunAsync(BrokerDelivery broker)
    {
        var contract = broker.Contract;
        var selection = Select(broker);
        if (await broker.PrepareAsync(selection))
        {
            await RunnersByType.GetOrAdd(contract, CreateRunner)(this, null, broker, selection, broker.Metadata, broker.Token);
        }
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

    private static Task RunCommand<T>(HandlerRunner runner, object? direct, BrokerDelivery? broker, ExecutionPolicy? selection,
        MessageMetadata metadata, CancellationToken token) where T : ICommand =>
        runner.RunCommandAsync(direct is null ? default! : (T)direct, broker, selection, metadata, token);

    private static Task RunEvent<T>(HandlerRunner runner, object? direct, BrokerDelivery? broker, ExecutionPolicy? selection,
        MessageMetadata metadata, CancellationToken token) where T : IEvent =>
        runner.RunEventAsync(direct is null ? default! : (T)direct, broker, selection, metadata, token);
}
