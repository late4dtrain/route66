using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Handling;

// One attempt covers the entire ordered group. The broker body and cache read outlive local retries.
internal static class HandlerGroup
{
    public static async Task RunAsync<T>(IServiceProvider services, DeliveryInfo delivery, ExecutionPolicy? selection,
        bool independent, T direct, BrokerDelivery? broker, Func<T, CancellationToken, Task> invoke, CancellationToken token,
        Func<bool>? inspectFactory = null) where T : IMessage
    {
        if (selection is null)
        {
            await invoke(broker is null ? direct : (T)await broker.ReadAsync(), token);
            return;
        }

        IHandlerExecutionPolicy? policy = null;
        var checkedOwnership = false;
        if (inspectFactory is not null)
        {
            // A factory hides the handler type. Check for a duplicate before constructing it.
            // A reservation-only policy retains its deferred activation contract.
            policy = selection.Resolve(services);
            var ownership = await ProbeAsync(policy, delivery, ProbePurpose.PreviousOwnership, token);
            if (ownership == ProbeResult.Committed)
            {
                return;
            }
            checkedOwnership = ownership != ProbeResult.Unsupported;
            independent = checkedOwnership && inspectFactory();
        }

        if (independent && selection.ProbePreviousOwnership)
        {
            var duplicate = broker is not null && await broker.CheckCacheAsync();
            if (!duplicate && policy is null)
            {
                var owner = selection.Resolve(services);
                duplicate = await ProbeAsync(owner, delivery, ProbePurpose.PreviousOwnership, token) == ProbeResult.Committed;
            }

            if (duplicate)
            {
                if (selection.HasRecovery)
                {
                    await RecoverAsync<T>(services, delivery, token);
                }
                return;
            }
        }

        if (independent)
        {
            await invoke(broker is null ? direct : (T)await broker.ReadAsync(), token);
            return;
        }

        var probeBeforeRead = selection.ProbePreviousOwnership;
        // Reuse a read-only factory lookup. A reservation-only policy still needs
        // the ordinary probe, which may open and roll back a reservation.
        if (broker is not null && probeBeforeRead && !checkedOwnership)
        {
            policy ??= selection.Resolve(services);
            if (await ProbeAsync(policy, delivery, ProbePurpose.BeforeMaterialization, token) == ProbeResult.Committed)
            {
                if (selection.HasRecovery) await RecoverAsync<T>(services, delivery, token);
                return;
            }
        }

        // A serializer may need the same connection pool. Complete reading before reserving.
        // If reading fails, a replica that committed during the read must still win.
        var message = direct;
        DeadLetterMessageException? readFailure = null;
        if (broker is not null)
        {
            try
            {
                message = (T)await broker.ReadAsync();
            }
            catch (DeadLetterMessageException error) when (probeBeforeRead)
            {
                readFailure = error;
            }
        }

        token.ThrowIfCancellationRequested();
        policy ??= selection.Resolve(services);
        var attempt = new HandlerAttempt<T>(delivery, token, invocationToken =>
            readFailure is null ? invoke(message, invocationToken) : Task.FromException(readFailure));
        if (await attempt.RunAsync(policy, token) == ExecutionOutcome.Duplicate && selection.HasRecovery)
        {
            await RecoverAsync<T>(services, delivery, token);
        }
    }

    // A store can finish a lookup after cancellation. Never turn that race into an
    // acknowledgement, a handler activation or a duplicate recovery callback.
    private static async ValueTask<ProbeResult> ProbeAsync(IHandlerExecutionPolicy policy, DeliveryInfo delivery,
        ProbePurpose purpose, CancellationToken token)
    {
        var result = await policy.ProbeAsync(delivery, purpose, token);
        token.ThrowIfCancellationRequested();
        return result;
    }

    // A registration may have been lost after an earlier deployment committed this delivery.
    // Only a positive probe may bypass the route fault. Never reserve fresh work with no handler.
    public static async Task MissingHandlerAsync<T>(IServiceProvider services, DeliveryInfo delivery,
        ExecutionPolicy? selection, CancellationToken token, Exception? error = null) where T : IEvent
    {
        token.ThrowIfCancellationRequested();
        if (selection is not null && (selection.HasRecovery || selection.ProbePreviousOwnership))
        {
            ProbeResult ownership;
            try
            {
                var policy = selection.Resolve(services);
                ownership = await ProbeAsync(policy, delivery, ProbePurpose.PreviousOwnership, token);
            }
            catch (Exception probeError) when (probeError is not OperationCanceledException)
            {
                // A failed lookup cannot turn a known route fault into a permanent handler rejection.
                token.ThrowIfCancellationRequested();
                throw new RequiredHandlerUnavailableException(typeof(T),
                    inner: error is null ? probeError : new AggregateException(error, probeError));
            }

            if (ownership == ProbeResult.Committed)
            {
                if (selection.HasRecovery)
                {
                    await RecoverAsync<T>(services, delivery, token);
                }
                return;
            }
        }

        token.ThrowIfCancellationRequested();
        throw new RequiredHandlerUnavailableException(typeof(T), inner: error);
    }

    private static async Task RecoverAsync<T>(IServiceProvider services, DeliveryInfo delivery, CancellationToken token)
        where T : IMessage
    {
        var recoveries = delivery.Endpoint is { } name
            ? services.GetKeyedServices<IDuplicateRecovery<T>>(name) : services.GetServices<IDuplicateRecovery<T>>();
        foreach (var recovery in recoveries)
        {
            token.ThrowIfCancellationRequested();
            await recovery.RecoverAsync(delivery, token);
        }
    }

    internal static async Task RecoverFilteredAsync<T>(IServiceProvider services, DeliveryInfo delivery,
        ExecutionPolicy selection, BrokerDelivery broker, CancellationToken token) where T : IMessage
    {
        var owner = selection.Resolve(services);
        var committed = await ProbeAsync(owner, delivery, ProbePurpose.PreviousOwnership, token) == ProbeResult.Committed;
        if (!committed && (selection.HasRecovery || selection.UseBrokerCache))
            committed = await broker.CheckCacheAsync();
        if (!committed) return;
        if (selection.HasRecovery) await RecoverAsync<T>(services, delivery, token);
        broker.ConfirmedDuplicate = true;
    }
}
