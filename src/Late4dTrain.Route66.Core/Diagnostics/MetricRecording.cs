using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Late4dTrain.Route66.Diagnostics;

// MeterListener callbacks run synchronously. Isolate only the instrumentation call so a listener
// cannot leak an admission slot or change a broker or maintenance outcome.
internal static class MetricRecording
{
    internal static void TryAdd(this UpDownCounter<long> counter, long value, in TagList tags)
    {
        try { counter.Add(value, tags); }
        catch (Exception) { }
    }

    internal static void TryAdd(this Counter<long> counter, long value, in TagList tags)
    {
        try { counter.Add(value, tags); }
        catch (Exception) { }
    }

    internal static void TryRecord(this Histogram<double> histogram, double value, in TagList tags)
    {
        try { histogram.Record(value, tags); }
        catch (Exception) { }
    }
}
