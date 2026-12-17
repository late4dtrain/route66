using System;
using System.Text.Json.Serialization;

namespace Late4dTrain.Route66.Sagas;

// What the saga engine stores for one saga, in a single write, so the state, the messages a step sent, and the record of
// which messages were handled can't get out of step with each other.
public class SagaRecord
{
    public SagaRecord(string? state, string? unsentMessages, string? handledMessageIds)
        : this(state, unsentMessages, handledMessageIds, null) { }

    [JsonConstructor]
    public SagaRecord(string? state, string? unsentMessages, string? handledMessageIds, DateTimeOffset? maintenanceAt)
    {
        State = state;
        UnsentMessages = unsentMessages;
        HandledMessageIds = handledMessageIds;
        MaintenanceAt = maintenanceAt?.ToUniversalTime();
    }

    // State is null on a terminal record with pending sends, completion markers or resume history.
    public string? State { get; }

    // JSON written by the saga engine: messages a step sent that haven't gone out yet. Null when there are none.
    public string? UnsentMessages { get; }

    // Opaque JSON written by the saga engine. Includes recent delivery keys, instance identity and owner.
    // Stores must preserve it even when only pending messages remain.
    public string? HandledMessageIds { get; }

    /// <summary>Earliest deadline, lease expiry or marker expiry. Save atomically with the JSON and version.</summary>
    public DateTimeOffset? MaintenanceAt { get; }
}
