using System.Security.Cryptography;

namespace Late4dTrain.Route66.Recoverability;

/// <summary>A validated snapshot of a handler retry policy, shared by concurrent deliveries.</summary>
public sealed class RecoverabilityPolicy
{
    private readonly TimeSpan _initialDelay;
    private readonly TimeSpan _maxDelay;
    private readonly double _multiplier;
    private readonly double _jitter;

    public RecoverabilityPolicy(RecoverabilityOptions options)
    {
        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }

        if (options.MaxRetries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options.MaxRetries), options.MaxRetries, "The retry count cannot be negative.");
        }

        if (options.InitialDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options.InitialDelay), options.InitialDelay, "The initial delay cannot be negative.");
        }

        if (options.MaxDelay < options.InitialDelay || options.MaxDelay > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
        {
            throw new ArgumentOutOfRangeException(nameof(options.MaxDelay), options.MaxDelay,
                "MaxDelay must be at least InitialDelay and at most 4,294,967,294 milliseconds.");
        }

        if (!double.IsFinite(options.BackoffMultiplier) || options.BackoffMultiplier < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options.BackoffMultiplier), options.BackoffMultiplier, "The backoff multiplier must be finite and at least 1.");
        }

        if (!double.IsFinite(options.JitterRatio) || options.JitterRatio is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options.JitterRatio), options.JitterRatio, "The jitter ratio must be between 0 and 1.");
        }

        if (!Enum.IsDefined(typeof(RetryExhaustionAction), options.OnExhaustion))
        {
            throw new ArgumentOutOfRangeException(nameof(options.OnExhaustion), options.OnExhaustion, "Unknown exhaustion action.");
        }

        Enabled = options.Enabled;
        MaxRetries = options.MaxRetries;
        _initialDelay = options.InitialDelay;
        _maxDelay = options.MaxDelay;
        _multiplier = options.BackoffMultiplier;
        _jitter = options.JitterRatio;
        ShouldRetry = options.ShouldRetry;
        OnExhaustion = options.OnExhaustion;
    }

    public bool Enabled { get; }
    public int MaxRetries { get; }
    public RetryExhaustionAction OnExhaustion { get; }
    internal Func<Exception, bool>? ShouldRetry { get; }

    /// <summary>Compute the bounded delay, including jitter, for a one-based retry number.</summary>
    public TimeSpan DelayFor(int retryNumber)
    {
        if (retryNumber < 1) throw new ArgumentOutOfRangeException(nameof(retryNumber));
        // .NET Standard has no Random.Shared. Sample independently across threads and application instances.
        const int range = 1 << 24;
        var sample = _jitter == 0 || _initialDelay == TimeSpan.Zero ? 0.5 : RandomNumberGenerator.GetInt32(range) / (double)range;
        return DelayFor(retryNumber, sample);
    }

    // Cap before jitter so even a long sequence of failures still spreads out at the cap.
    // Clamp again afterwards so positive jitter never violates the configured maximum.
    internal TimeSpan DelayFor(int retryNumber, double sample)
    {
        if (_initialDelay == TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var ticks = Math.Min(_maxDelay.Ticks, _initialDelay.Ticks * Math.Pow(_multiplier, retryNumber - 1));
        var jittered = ticks * (1 + (2 * sample - 1) * _jitter);
        return TimeSpan.FromTicks((long)Math.Min(_maxDelay.Ticks, Math.Round(jittered)));
    }
}
