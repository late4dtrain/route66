using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Late4dTrain.Route66.Diagnostics;

// The instruments Route66 records into. With dependency injection there is one per service provider, created through its
// IMeterFactory when AddMetrics() has registered one, so separate providers keep their measurements apart. Code without
// dependency injection uses Shared.
public sealed class Route66Metrics
{
    // OpenTelemetry's advice for messaging durations, in seconds.
    private static readonly IReadOnlyList<double> DurationBucketBoundaries =
        new[] { 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10 };

    public Route66Metrics(IMeterFactory? meterFactory = null)
    {
        Meter = meterFactory?.Create(new MeterOptions(Route66Telemetry.MeterName) { Version = Route66Telemetry.Version })
            ?? new Meter(Route66Telemetry.MeterName, Route66Telemetry.Version);

        SentMessages = Meter.CreateCounter<long>(
            "messaging.client.sent.messages", "{message}", "Number of messages producer attempted to send to the broker.");
        OperationDuration = CreateDurationHistogram(
            "messaging.client.operation.duration", "Duration of messaging operation initiated by a producer or consumer client.");
        ConsumedMessages = Meter.CreateCounter<long>(
            "messaging.client.consumed.messages", "{message}", "Number of messages that were delivered to the application.");
        ProcessDuration = CreateDurationHistogram(
            "messaging.process.duration", "Duration of processing operation.");
        HandlerDuration = CreateDurationHistogram(
            "route66.handler.duration", "How long a message's handlers took, whichever transport it came by.");
        HandlerRetries = Meter.CreateCounter<long>(
            "route66.handler.retries", "{retry}", "Handler retry attempts started within a delivery.");
        SkippedMessages = Meter.CreateCounter<long>(
            "route66.skipped_messages", "{message}", "Received messages skipped because this application had already handled them.");
        UnhandledEvents = Meter.CreateCounter<long>(
            "route66.unhandled_events", "{event}", "Received events with no handler on an optional route.");
        Settlements = Meter.CreateCounter<long>(
            "route66.settlements", "{settlement}", "Broker settlement calls by operation, processing result and local completion status.");
        QueryDuration = CreateDurationHistogram(
            "route66.query.duration", "How long a query sent over a broker took to be answered, from sending it to reading its answer.");
        AdmissionDuration = CreateDurationHistogram(
            "route66.admission.wait.duration", "Time waiting for broker admission, including rejected and cancelled calls.");
        AdmissionQueued = Meter.CreateUpDownCounter<long>(
            "route66.admission.queued", "{caller}", "Callers waiting for capacity.");
        AdmissionInFlight = Meter.CreateUpDownCounter<long>(
            "route66.admission.inflight", "{operation}", "Admitted operations awaiting disposal.");
        AdmissionAvailable = Meter.CreateUpDownCounter<long>(
            "route66.admission.available", "{permit}", "Free concurrency permits for the current circuit state.");
        AdmissionRejected = Meter.CreateCounter<long>(
            "route66.admission.rejected", "{operation}", "Rejected admissions.");
        CircuitTransitions = Meter.CreateCounter<long>(
            "route66.circuit.transitions", "{transition}", "Circuit transitions to open, probing or closed.");
        BrokerThrottled = Meter.CreateCounter<long>(
            "route66.broker.throttled", "{operation}", "Broker throttling responses.");
        PurgeDuration = CreateDurationHistogram(
            "route66.receipts.purge.duration", "Duration of one receipt purge page, including failures.");
    }

    public static Route66Metrics Shared { get; } = new();

    // Other Route66 packages create their own instruments on this meter, so they share its name and lifetime.
    public Meter Meter { get; }

    /// <summary>Record a skipped delivery with a stable, low-cardinality reason.</summary>
    public void RecordSkipped(Type contract, string reason)
    {
        SkippedMessages.TryAdd(1, new TagList { { "route66.message.type", contract.FullName }, { "route66.skip_reason", reason } });
        Activity.Current?.SetTag("route66.skip_reason", reason);
    }

    /// <summary>Measure a single purge page without letting a listener mask its result.</summary>
    public void RecordPurgeDuration(string feature, TimeSpan elapsed) =>
        PurgeDuration.TryRecord(elapsed.TotalSeconds, new TagList { { "route66.feature", feature } });

    internal Counter<long> SentMessages { get; }
    internal Histogram<double> OperationDuration { get; }
    internal Counter<long> ConsumedMessages { get; }
    internal Histogram<double> ProcessDuration { get; }
    internal Histogram<double> HandlerDuration { get; }
    internal Counter<long> HandlerRetries { get; }
    internal Counter<long> SkippedMessages { get; }
    internal Counter<long> UnhandledEvents { get; }
    internal Counter<long> Settlements { get; }
    internal Histogram<double> QueryDuration { get; }
    internal Histogram<double> AdmissionDuration { get; }
    internal UpDownCounter<long> AdmissionQueued { get; }
    internal UpDownCounter<long> AdmissionInFlight { get; }
    internal UpDownCounter<long> AdmissionAvailable { get; }
    internal Counter<long> AdmissionRejected { get; }
    internal Counter<long> CircuitTransitions { get; }
    internal Counter<long> BrokerThrottled { get; }
    public Histogram<double> PurgeDuration { get; }

    private Histogram<double> CreateDurationHistogram(string name, string description)
    {
        return Meter.CreateHistogram(name, "s", description, tags: null,
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = DurationBucketBoundaries });
    }
}
