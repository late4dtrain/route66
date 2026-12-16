using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Late4dTrain.Route66.Sagas;

// Engine metadata shares the handled-ID column so a step commits it with the state and outbox.
// The instance ID survives both version changes and eviction of the original start message.
internal sealed class SagaHistory
{
    public string InstanceId { get; set; } = string.Empty;
    public string? Owner { get; set; }
    public List<string> MessageIds { get; set; } = new();

    public static SagaHistory Read(StoredSagaState stored)
    {
        var json = stored.HandledMessageIds;
        if (json is null || json.TrimStart().StartsWith("[", StringComparison.Ordinal))
        {
            // Earlier records have only an array. Racing handlers reading the same legacy version
            // must derive the same identity, which the first successful writer will persist.
            return new SagaHistory
            {
                InstanceId = "legacy:" + stored.Version,
                MessageIds = json is null ? new List<string>() : JsonSerializer.Deserialize<List<string>>(json)!
            };
        }

        var history = JsonSerializer.Deserialize<SagaHistory>(json);
        if (history is null || string.IsNullOrEmpty(history.InstanceId) || history.MessageIds is null)
        {
            throw new JsonException("Invalid saga delivery history.");
        }

        return history;
    }

    public bool BelongsTo(string source) => Owner is null || Owner == source;

    // Draining an outbox can advance the version before the next handler runs. Persist the legacy
    // instance identity on that write, too, so callers already waiting on it can still proceed.
    public StoredSagaState ForDelivery(StoredSagaState stored, string source)
    {
        if (Owner is not null)
        {
            return stored;
        }

        Owner = source;
        return new StoredSagaState(stored.State, stored.UnsentMessages, JsonSerializer.Serialize(this), stored.Version);
    }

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
