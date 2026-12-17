using System;
using System.Text.Json.Serialization;

namespace Late4dTrain.Route66.Sagas;

// A saga's record as stored, with its version. Version is opaque: each store chooses its own, such as a counter or an ETag.
public class StoredSagaState : SagaRecord
{
    public StoredSagaState(string? state, string? unsentMessages, string? handledMessageIds, string version)
        : this(state, unsentMessages, handledMessageIds, version, null) { }

    [JsonConstructor]
    public StoredSagaState(string? state, string? unsentMessages, string? handledMessageIds, string version, DateTimeOffset? maintenanceAt)
        : base(state, unsentMessages, handledMessageIds, maintenanceAt)
    {
        Version = version;
    }

    public string Version { get; }
}
