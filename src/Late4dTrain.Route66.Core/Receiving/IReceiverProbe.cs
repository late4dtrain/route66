namespace Late4dTrain.Route66.Receiving;

/// <summary>Local state only. Reading a probe never connects to a broker or changes intake.</summary>
public interface IReceiverProbe
{
    /// <summary>Configured event or recovery endpoint. Assign a monitoring alias to an unnamed receiver.</summary>
    string? EndpointId { get; }
    ReceiverSnapshot Snapshot { get; }
    /// <summary>Callbacks in progress, including settlement.</summary>
    int ActiveCallbacks { get; }
}
