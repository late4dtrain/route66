namespace Late4dTrain.Route66.Receiving;

/// <summary>Import a bounded page from a configured native source through its original recovery binding.</summary>
public interface IDeadLetterImporter
{
    string EndpointId { get; }
    IBrokerRecovery Recovery { get; }
    Task<int> ImportAsync(int maximum, CancellationToken cancellationToken = default);
}
