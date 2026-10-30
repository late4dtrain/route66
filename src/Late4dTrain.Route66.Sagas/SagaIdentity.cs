namespace Late4dTrain.Route66.Sagas;

// Which saga: its name and key.
public class SagaIdentity
{
    public SagaIdentity(string sagaName, string sagaKey)
    {
        SagaName = sagaName;
        SagaKey = sagaKey;
    }

    public string SagaName { get; }
    public string SagaKey { get; }
}
