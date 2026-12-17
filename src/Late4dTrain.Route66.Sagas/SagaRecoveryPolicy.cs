using System;
using System.Text.Json.Serialization;

namespace Late4dTrain.Route66.Sagas;

public enum SagaMissingState
{
    Skip,
    Reject,
    Defer
}

/// <summary>Maximum attempts includes the original send. The first failed send starts the age budget.</summary>
public sealed class SagaSendRetryPolicy
{
    public SagaSendRetryPolicy(int maxAttempts, TimeSpan retryDelay, TimeSpan maxAge)
    {
        if (maxAttempts < 1 || maxAttempts > 10000)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        }
        if (retryDelay < TimeSpan.FromMilliseconds(1) || retryDelay > TimeSpan.FromDays(365))
        {
            throw new ArgumentOutOfRangeException(nameof(retryDelay));
        }
        if (maxAge < retryDelay || maxAge > TimeSpan.FromDays(3650))
        {
            throw new ArgumentOutOfRangeException(nameof(maxAge));
        }

        MaxAttempts = maxAttempts;
        RetryDelay = retryDelay;
        MaxAge = maxAge;
    }

    public int MaxAttempts { get; }
    public TimeSpan RetryDelay { get; }
    public TimeSpan MaxAge { get; }
}

/// <summary>A previous committed step still owns the head of the saga's outgoing queue.</summary>
public sealed class SagaSendBlockedException : InvalidOperationException
{
    internal SagaSendBlockedException(bool quarantined, DateTimeOffset? retryAt)
        : base(quarantined ? "The saga is blocked by a quarantined outgoing message." :
            "The saga is waiting for the next retry of an outgoing message.")
    {
        IsQuarantined = quarantined;
        RetryAt = retryAt;
    }

    public bool IsQuarantined { get; }
    public DateTimeOffset? RetryAt { get; }
}

internal sealed class SagaSendFailure
{
    public int Version { get; set; }
    public string MessageId { get; set; } = string.Empty;
    public int Attempts { get; set; }
    [JsonRequired]
    public DateTimeOffset FirstFailure { get; set; }
    [JsonRequired]
    public DateTimeOffset ExpiresAt { get; set; }
    [JsonRequired]
    public DateTimeOffset? RetryAt { get; set; }
    public string Code { get; set; } = string.Empty;
    public bool Quarantined => RetryAt is null;

    public bool IsBlocked(DateTimeOffset now) => Quarantined || RetryAt > now;
}

internal sealed class CompletionMarker
{
    public string InstanceId { get; set; } = string.Empty;
    public string[] Receipts { get; set; } = Array.Empty<string>();
    [JsonRequired]
    public DateTimeOffset ExpiresAt { get; set; }
    public bool AllowKeyReuse { get; set; }
}

internal sealed class SagaResumeAudit
{
    public string OperationId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string Revision { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    [JsonRequired]
    public DateTimeOffset At { get; set; }
    public SagaSendFailure Failure { get; set; } = null!;
}
