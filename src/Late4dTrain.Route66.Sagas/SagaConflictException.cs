using System;

namespace Late4dTrain.Route66.Sagas;

// Thrown by a store when another message changed, created or terminated the saga since its state was loaded.
public class SagaConflictException : Exception
{
    public SagaConflictException(string sagaName, string sagaKey)
        : base($"The {sagaName} saga with key {sagaKey} was changed by another message since its state was loaded.")
    {
        SagaName = sagaName;
        SagaKey = sagaKey;
    }

    public string SagaName { get; }
    public string SagaKey { get; }
}
