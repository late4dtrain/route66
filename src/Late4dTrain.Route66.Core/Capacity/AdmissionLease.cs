namespace Late4dTrain.Route66.Capacity;

/// <summary>Report only confirmed success or a classified dependency failure. Disposal alone has a neutral outcome.</summary>
public sealed class AdmissionLease : IDisposable
{
    private DestinationGate? _owner;
    private readonly long _generation;
    private int _result;

    internal AdmissionLease(DestinationGate owner, long generation)
    {
        _owner = owner;
        _generation = generation;
    }

    public void Success() => Interlocked.CompareExchange(ref _result, 1, 0);
    public void Failure(bool throttled = false) => Interlocked.CompareExchange(ref _result, throttled ? 3 : 2, 0);

    public void Dispose()
    {
        var owner = Interlocked.Exchange(ref _owner, null);
        var result = Volatile.Read(ref _result);
        owner?.Release(_generation, result == 1, result >= 2, result == 3);
    }
}
