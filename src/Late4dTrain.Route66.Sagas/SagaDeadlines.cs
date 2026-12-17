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
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128)
        {
            throw new ArgumentException("A deadline name must contain 1 to 128 characters.", nameof(name));
        }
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

    public bool Owns(SagaDeadline other, DateTimeOffset now) =>
        InstanceId == other.InstanceId && Generation == other.Generation && Name == other.Name &&
        MessageId == other.MessageId && LeaseId is not null && LeaseId == other.LeaseId && LeaseUntil > now;
}

// The DI package supplies a fresh scope for the original continuation only.
internal sealed class SagaDeadlineHandler
{
    private readonly Func<string> _getSagaName;

    public SagaDeadlineHandler(Func<string> getSagaName, Type contract,
        Func<SagaDeadline, string, Func<JsonElement, object?>?, CancellationToken, Task> invoke)
    {
        _getSagaName = getSagaName;
        Contract = contract;
        Invoke = invoke;
    }

    public string SagaName => _getSagaName();
    public Type Contract { get; }
    public Func<SagaDeadline, string, Func<JsonElement, object?>?, CancellationToken, Task> Invoke { get; }
}
