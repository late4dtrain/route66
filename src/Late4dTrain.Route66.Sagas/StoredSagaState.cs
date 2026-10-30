namespace Late4dTrain.Route66.Sagas;

// A saga's state as stored. Version is opaque: each store chooses its own, such as a counter, a row version or an ETag.
public class StoredSagaState
{
    public StoredSagaState(string state, string version)
    {
        State = state;
        Version = version;
    }

    public string State { get; }
    public string Version { get; }
}
