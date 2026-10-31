namespace Late4dTrain.Route66.Sagas;

internal enum SagaLifecycleRole
{
    Start,
    Continue,
    End,
    Cancel
}

internal enum SagaOutcome
{
    None,
    Finished,
    Cancelled
}
