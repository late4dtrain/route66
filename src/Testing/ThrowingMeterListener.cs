using System.Diagnostics.Metrics;
using Late4dTrain.Route66.Diagnostics;
using Shouldly;

namespace Late4dTrain.Route66.Testing;

// Target just the test provider's instrument, even when unrelated tests run concurrently.
internal sealed class ThrowingMeterListener : IDisposable
{
    private readonly MeterListener _listener = new();
    private int _calls;

    public ThrowingMeterListener(Route66Metrics metrics, string name)
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter == metrics.Meter && instrument.Name == name)
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((_, _, _, _) => Fail());
        _listener.SetMeasurementEventCallback<double>((_, _, _, _) => Fail());
        _listener.Start();
    }

    private void Fail()
    {
        Interlocked.Increment(ref _calls);
        throw new InvalidOperationException("Injected metric listener failure.");
    }

    public void ThenTheListenerRan() => Volatile.Read(ref _calls).ShouldBeGreaterThan(0);

    public void Dispose() => _listener.Dispose();
}
