using System;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Late4dTrain.Route66.Diagnostics;

namespace Late4dTrain.Route66.Sagas;

// The sagas' instruments, on Route66's meter: one set for each Route66Metrics, so each service provider keeps its own.
internal sealed class SagaMetrics
{
    public const string AlreadyHandled = "already_handled";
    public const string NotRunning = "not_running";
    public const string InstanceChanged = "instance_changed";

    private const string SagaNameTag = "route66.saga.name";
    private const string SkipReasonTag = "route66.saga.skip_reason";

    private static readonly ConditionalWeakTable<Route66Metrics, SagaMetrics> ByRoute66Metrics = new();

    private readonly Counter<long> _conflicts;
    private readonly Counter<long> _skippedMessages;
    private readonly Counter<long> _recovery;
    private readonly Histogram<double> _retryAge;

    private SagaMetrics(Meter meter)
    {
        _recovery = meter.CreateCounter<long>("route66.saga.recovery", "{operation}");
        _retryAge = meter.CreateHistogram<double>("route66.saga.retry_age", "s");
        _conflicts = meter.CreateCounter<long>(
            "route66.saga.conflicts", "{conflict}", "Saga steps run again because another message changed the saga first.");
        _skippedMessages = meter.CreateCounter<long>(
            "route66.saga.skipped_messages", "{message}", "Messages a saga skipped: already handled, or no saga running for them.");
    }

    public static SagaMetrics For(Route66Metrics metrics)
    {
        return ByRoute66Metrics.GetValue(metrics, route66Metrics => new SagaMetrics(route66Metrics.Meter));
    }

    public void Conflict(string sagaName) => Count(_conflicts, new TagList { { SagaNameTag, sagaName } });

    public void Recovery(string outcome) =>
        Count(_recovery, new TagList { { "route66.outcome", outcome } });

    public void RetryAge(double seconds)
    {
        try { _retryAge.Record(Math.Max(0, seconds)); }
        catch (Exception) { }
    }

    public void Skipped(string sagaName, string reason)
    {
        Count(_skippedMessages, new TagList { { SagaNameTag, sagaName }, { SkipReasonTag, reason } });
    }

    // MeterListener callbacks are synchronous. Never change a step's outcome for a broken observer.
    private static void Count(Counter<long> counter, in TagList tags)
    {
        try { counter.Add(1, tags); }
        catch (Exception) { }
    }
}
