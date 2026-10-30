using System.Diagnostics;

namespace Late4dTrain.Route66.Diagnostics;

internal static class Durations
{
    public static double SecondsSince(long startedAt)
    {
        return (Stopwatch.GetTimestamp() - startedAt) / (double)Stopwatch.Frequency;
    }
}
