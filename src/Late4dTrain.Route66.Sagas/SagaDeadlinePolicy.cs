using System;

namespace Late4dTrain.Route66.Sagas;

/// <summary>Execution and retry limits for one generation of a durable saga deadline.</summary>
public sealed class SagaDeadlinePolicy
{
    internal static SagaDeadlinePolicy Default { get; } = new(5, TimeSpan.FromMinutes(1),
        TimeSpan.FromDays(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10));

    public SagaDeadlinePolicy(int maxAttempts, TimeSpan retryDelay, TimeSpan maxAge,
        TimeSpan leaseDuration, TimeSpan executionTimeout)
    {
        if (maxAttempts is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        if (retryDelay < TimeSpan.FromMilliseconds(1) || retryDelay > TimeSpan.FromDays(365))
            throw new ArgumentOutOfRangeException(nameof(retryDelay));
        if (maxAge < retryDelay || maxAge > TimeSpan.FromDays(3650))
            throw new ArgumentOutOfRangeException(nameof(maxAge));
        // Renewal waits one third of a lease. Avoid truncating this to a synchronous delay.
        if (leaseDuration < TimeSpan.FromMilliseconds(3) || leaseDuration > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(leaseDuration));
        if (executionTimeout < TimeSpan.FromMilliseconds(1) || executionTimeout > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(executionTimeout));

        MaxAttempts = maxAttempts;
        RetryDelay = retryDelay;
        MaxAge = maxAge;
        LeaseDuration = leaseDuration;
        ExecutionTimeout = executionTimeout;
    }

    public int MaxAttempts { get; }
    public TimeSpan RetryDelay { get; }
    public TimeSpan MaxAge { get; }
    public TimeSpan LeaseDuration { get; }
    public TimeSpan ExecutionTimeout { get; }
}
