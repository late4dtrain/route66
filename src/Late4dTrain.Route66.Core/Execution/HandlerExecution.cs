using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.Execution;

public enum ExecutionOutcome { Handled, Duplicate }
public enum ProbePurpose { BeforeMaterialization, PreviousOwnership }
public enum ProbeResult { Unknown, Committed, Unsupported }

/// <summary>One scoped owner of the complete handler group for a command or event.</summary>
public interface IHandlerExecutionPolicy
{
    /// <summary>Release all resources before returning. PreviousOwnership must be read-only.
    /// Return Unsupported if commitment can only be checked by acquiring a reservation.</summary>
    ValueTask<ProbeResult> ProbeAsync(DeliveryInfo delivery, ProbePurpose purpose, CancellationToken token);

    /// <summary>Invoke once inside the boundary or return Duplicate for previously committed work.</summary>
    Task<ExecutionOutcome> ExecuteAsync<T>(HandlerAttempt<T> attempt, CancellationToken token) where T : IMessage;
}

/// <summary>A single-use invocation. A deferred decoding failure is surfaced only on invocation.</summary>
public sealed class HandlerAttempt<T> where T : IMessage
{
    private Func<CancellationToken, Task>? _invoke;
    private readonly CancellationToken _deliveryToken;
    private int _completed;

    internal HandlerAttempt(DeliveryInfo delivery, CancellationToken token, Func<CancellationToken, Task> invoke)
    {
        _deliveryToken = token;
        Delivery = delivery;
        _invoke = invoke;
    }

    public DeliveryInfo Delivery { get; }

    public async Task InvokeAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var invoke = Interlocked.Exchange(ref _invoke, null)
            ?? throw new InvalidOperationException("A handler attempt can only be invoked once while the policy is active.");
        _deliveryToken.ThrowIfCancellationRequested();
        using var linked = token != _deliveryToken && token.CanBeCanceled && _deliveryToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(token, _deliveryToken) : null;
        await invoke(linked?.Token ?? (token.CanBeCanceled ? token : _deliveryToken));
        Volatile.Write(ref _completed, 1);
    }

    internal async Task<ExecutionOutcome> RunAsync(IHandlerExecutionPolicy policy, CancellationToken token)
    {
        try
        {
            var outcome = await policy.ExecuteAsync(this, token);
            if (outcome == ExecutionOutcome.Handled && Volatile.Read(ref _completed) == 1 ||
                outcome == ExecutionOutcome.Duplicate && _invoke is not null)
            {
                return outcome;
            }

            throw new InvalidOperationException("The execution policy returned an outcome inconsistent with the handler attempt.");
        }
        finally
        {
            Interlocked.Exchange(ref _invoke, null);
        }
    }
}

/// <summary>Immutable configuration selected before resolving any scoped dependency.</summary>
public sealed class ExecutionPolicy
{
    public ExecutionPolicy(Func<IServiceProvider, IHandlerExecutionPolicy> resolve, bool useBrokerCache,
        bool deferCommandActivation, bool hasRecovery)
        : this(resolve, useBrokerCache, deferCommandActivation, hasRecovery, probePreviousOwnership: false) { }

    /// <summary>Opt into pre-decode probes for broker deliveries and read-only previous ownership checks for independent handlers.</summary>
    public ExecutionPolicy(Func<IServiceProvider, IHandlerExecutionPolicy> resolve, bool useBrokerCache,
        bool deferCommandActivation, bool hasRecovery, bool probePreviousOwnership, bool inspectCommandFactory = false)
    {
        Resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        UseBrokerCache = useBrokerCache;
        DeferCommandActivation = deferCommandActivation;
        HasRecovery = hasRecovery;
        ProbePreviousOwnership = hasRecovery || probePreviousOwnership;
        InspectCommandFactory = inspectCommandFactory && deferCommandActivation && !hasRecovery && probePreviousOwnership;
    }

    internal Func<IServiceProvider, IHandlerExecutionPolicy> Resolve { get; }
    internal bool UseBrokerCache { get; }
    internal bool DeferCommandActivation { get; }
    internal bool HasRecovery { get; }
    internal bool ProbePreviousOwnership { get; }
    internal bool InspectCommandFactory { get; }
}

public delegate ExecutionPolicy? ExecutionPolicySelector(Type contract);

public delegate ExecutionPolicy? EndpointExecutionPolicySelector(string endpoint, Type contract);
public delegate Recoverability.RecoverabilityPolicy? EndpointRetrySelector(string endpoint, Type contract);
