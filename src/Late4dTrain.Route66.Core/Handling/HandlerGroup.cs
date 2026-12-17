using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Handling;

// One attempt covers the entire ordered group. The broker body and cache read outlive local retries.
internal static class HandlerGroup
{
    public static async Task RunAsync<T>(IServiceProvider services, DeliveryInfo delivery, ExecutionPolicy? selection,
        bool independent, T direct, BrokerDelivery? broker, Func<T, CancellationToken, Task> invoke, CancellationToken token) where T : IMessage
    {
        if (selection is null)
        {
            await invoke(broker is null ? direct : (T)await broker.ReadAsync(), token);
            return;
        }

        if (independent)
        {
            if (selection.HasRecovery &&
                ((broker is not null && await broker.CheckCacheAsync()) ||
                 await selection.Resolve(services).ProbeAsync(delivery, ProbePurpose.PreviousOwnership, token) == ProbeResult.Committed))
            {
                await RecoverAsync<T>(services, delivery, token);
                return;
            }

            await invoke(broker is null ? direct : (T)await broker.ReadAsync(), token);
            return;
        }

        var policy = selection.Resolve(services);
        if (broker is not null && selection.HasRecovery &&
            await policy.ProbeAsync(delivery, ProbePurpose.BeforeMaterialization, token) == ProbeResult.Committed)
        {
            await RecoverAsync<T>(services, delivery, token);
            return;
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
            catch (DeadLetterMessageException error) when (selection.HasRecovery)
            {
                readFailure = error;
            }
        }

        token.ThrowIfCancellationRequested();
        var attempt = new HandlerAttempt<T>(delivery, token, invocationToken =>
            readFailure is null ? invoke(message, invocationToken) : Task.FromException(readFailure));
        if (await attempt.RunAsync(policy, token) == ExecutionOutcome.Duplicate && selection.HasRecovery)
        {
            await RecoverAsync<T>(services, delivery, token);
        }
    }

    private static async Task RecoverAsync<T>(IServiceProvider services, DeliveryInfo delivery, CancellationToken token)
        where T : IMessage
    {
        foreach (var recovery in services.GetServices<IDuplicateRecovery<T>>())
        {
            token.ThrowIfCancellationRequested();
            await recovery.RecoverAsync(delivery, token);
        }
    }
}
