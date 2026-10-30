namespace Late4dTrain.Route66.Sagas;

// Settings every saga shares, from Route66SagaOptions.
internal class SagaSettings
{
    public SagaSettings(int handledMessageIdsToKeep)
    {
        HandledMessageIdsToKeep = handledMessageIdsToKeep;
    }

    public int HandledMessageIdsToKeep { get; }
}
