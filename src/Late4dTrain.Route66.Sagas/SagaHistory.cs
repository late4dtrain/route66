using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Late4dTrain.Route66.Sagas;

// Engine metadata shares the handled-ID column so a step commits it with the state and outbox.
// The instance ID survives both version changes and eviction of the original start message.
internal sealed class SagaHistory
{
    public string InstanceId { get; set; } = string.Empty;
    public string Owner { get; set; } = string.Empty;
    [JsonRequired]
    public List<string> MessageIds { get; set; } = new();

    public static SagaHistory Read(StoredSagaState stored)
    {
        var json = stored.HandledMessageIds ?? throw new JsonException("Missing saga delivery history.");
        var history = JsonSerializer.Deserialize<SagaHistory>(json);
        if (history is null || string.IsNullOrWhiteSpace(history.InstanceId) || string.IsNullOrWhiteSpace(history.Owner)
            || history.MessageIds is null || history.MessageIds.Count == 0 || history.MessageIds.Exists(string.IsNullOrWhiteSpace))
        {
            throw new JsonException("Invalid saga delivery history.");
        }

        return history;
    }

    public bool BelongsTo(string source) => Owner == source;

    public string Remember(string messageId, SagaSettings settings)
    {
        Owner = settings.Source;
        MessageIds.Add(messageId);
        if (MessageIds.Count > settings.HandledMessageIdsToKeep)
        {
            MessageIds.RemoveRange(0, MessageIds.Count - settings.HandledMessageIdsToKeep);
        }

        return JsonSerializer.Serialize(this);
    }
}
