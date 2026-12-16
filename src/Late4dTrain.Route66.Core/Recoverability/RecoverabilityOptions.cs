namespace Late4dTrain.Route66.Recoverability;

/// <summary>What a receiver does after the last failed handler attempt. Direct callers always get the exception.</summary>
public enum RetryExhaustionAction
{
    /// <summary>Reject the delivery permanently. A brokered query also gets a failure reply.</summary>
    DeadLetter,

    /// <summary>Use the transport's normal failure behavior, including possible broker redelivery.</summary>
    TransportDefault
}

/// <summary>Local retries within a single dispatch. No policy applies until explicitly configured.</summary>
public sealed class RecoverabilityOptions
{
    /// <summary>Disable an inherited policy for a particular contract or switch off a configured policy.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Number of additional attempts after the first failure.</summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>Delay before the first retry, before jitter. Zero makes every retry immediate.</summary>
    public TimeSpan InitialDelay { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Upper bound on the delay, including jitter.</summary>
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Growth factor between successive delays. Use 1 for a constant base delay.</summary>
    public double BackoffMultiplier { get; set; } = 2;

    /// <summary>Random variation as a fraction of the base delay, from 0 to 1. Zero disables jitter.</summary>
    public double JitterRatio { get; set; } = 0.2;

    /// <summary>Return false to reject a permanent failure immediately. Cancellation and explicit rejection always bypass retries.</summary>
    public Func<Exception, bool>? ShouldRetry { get; set; }

    public RetryExhaustionAction OnExhaustion { get; set; } = RetryExhaustionAction.DeadLetter;
}
