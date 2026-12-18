using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Sagas;

/// <summary>Deadline changes commit with the saga step. They never send a broker message.</summary>
public static class SagaDeadlines
{
    public static void SetDeadline<TState, TMessage, TContinuation>(this ISagaContext<TState, TMessage> context,
        string name, DateTimeOffset dueAt, TContinuation continuation) where TState : class where TContinuation : IMessage
    {
        Context(context, name).SetDeadline(name, dueAt, continuation);
    }

    public static bool CancelDeadline<TState, TMessage>(this ISagaContext<TState, TMessage> context,
        string name) where TState : class => Context(context, name).CancelDeadline(name);

    private static ISagaDeadlineWriter Context(object context, string name)
    {
        SagaRecoveryOperations.ValidateText(name, nameof(name));
        return context as ISagaDeadlineWriter ?? throw new InvalidOperationException("Deadlines require an active saga context.");
    }
}

internal interface ISagaDeadlineWriter
{
    void SetDeadline<T>(string name, DateTimeOffset dueAt, T message) where T : IMessage;
    bool CancelDeadline(string name);
}

internal sealed class SagaDeadline
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Version { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EventMetadata? Event { get; set; }
    public string Name { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public string Generation { get; set; } = string.Empty;
    public string MessageId { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public string CausationId { get; set; } = string.Empty;
    public string Contract { get; set; } = string.Empty;
    public JsonElement Message { get; set; }
    [JsonRequired]
    public DateTimeOffset DueAt { get; set; }
    public string? LeaseId { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? FirstFailure { get; set; }
    public DateTimeOffset? RetryAt { get; set; }
    public string? ReasonCode { get; set; }
    public string? QuarantineRevision { get; set; }

    [JsonIgnore]
    public DateTimeOffset EligibleAt => LeaseUntil ?? RetryAt ?? DueAt;

    public bool HasValidMetadata(string instanceId)
    {
        return Version is 0 or 1 && (Version == 0 || Kind is "event" or "command") &&
            Name is { Length: <= 128 } && MessageMetadata.IsValidIdentifier(Name) &&
            MessageMetadata.IsValidIdentifier(Generation) && MessageMetadata.IsValidIdentifier(Contract) &&
            InstanceId == instanceId && CausationId is not null &&
            MessageMetadata.IsValidIdentity(MessageId, CorrelationId, CausationId) &&
            Message.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) &&
            LeaseUntil.HasValue == (LeaseId is not null) && (LeaseId is null || !string.IsNullOrWhiteSpace(LeaseId)) &&
            Attempts is >= 0 and <= 10000 && (FirstFailure.HasValue == (ReasonCode is not null)) &&
            (ReasonCode is null or "mapping" or "conversion" or "handler" or "timeout" or "lease_expired" or "age_limit") &&
            (QuarantineRevision is null || (Attempts > 0 && Guid.TryParseExact(QuarantineRevision, "N", out _) &&
                FirstFailure.HasValue && LeaseId is null && RetryAt is null)) &&
            (RetryAt is null || (FirstFailure.HasValue && LeaseId is null && RetryAt >= FirstFailure)) &&
            (Attempts == 0 || FirstFailure.HasValue || LeaseId is not null);
    }

    public bool Owns(SagaDeadline other) =>
        InstanceId == other.InstanceId && Generation == other.Generation && Name == other.Name &&
        MessageId == other.MessageId && LeaseId is not null && LeaseId == other.LeaseId;
}

// The DI package supplies a fresh scope for the original continuation only.
internal sealed class SagaDeadlineHandler
{
    private readonly Func<string> _getSagaName;

    public SagaDeadlineHandler(Func<string> getSagaName, Type contract,
        Func<SagaDeadlineLease, string, Func<JsonElement, object?>?, CancellationToken, Task> invoke)
    {
        _getSagaName = getSagaName;
        Contract = contract;
        Invoke = invoke;
    }

    public string SagaName => _getSagaName();
    public Type Contract { get; }
    public Func<SagaDeadlineLease, string, Func<JsonElement, object?>?, CancellationToken, Task> Invoke { get; }
}

internal sealed class SagaDeadlineConversionException : Exception { }
