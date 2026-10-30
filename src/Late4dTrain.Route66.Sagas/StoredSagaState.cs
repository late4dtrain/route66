namespace Late4dTrain.Route66.Sagas;

// A saga's record as stored, with its version. Version is opaque: each store chooses its own, such as a counter or an ETag.
public class StoredSagaState : SagaRecord
{
    public StoredSagaState(string? state, string? unsentMessages, string? handledMessageIds, string version)
        : base(state, unsentMessages, handledMessageIds)
    {
        Version = version;
    }

    public string Version { get; }
}
