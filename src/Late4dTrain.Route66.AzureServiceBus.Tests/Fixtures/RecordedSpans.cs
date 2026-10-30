using System.Collections.Concurrent;
using System.Diagnostics;
using Late4dTrain.Route66.Diagnostics;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

// Records every span Route66 finishes. The listener is shared by the whole test run, so tests find their own spans by the
// trace they started.
public static class RecordedSpans
{
    private static readonly ConcurrentQueue<Activity> Stopped = new();

    private static readonly ActivityListener Listener = CreateListener();

    // Starts a span for the test's own work to run under; its trace ID finds the spans that work caused.
    public static Activity BeginTrace()
    {
        _ = Listener;
        return new Activity("route66-test").SetIdFormat(ActivityIdFormat.W3C).Start();
    }

    public static IReadOnlyList<Activity> In(ActivityTraceId traceId)
    {
        return Stopped.Where(span => span.TraceId == traceId).ToList();
    }

    private static ActivityListener CreateListener()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Route66Telemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = Stopped.Enqueue
        };
        ActivitySource.AddActivityListener(listener);

        return listener;
    }
}
