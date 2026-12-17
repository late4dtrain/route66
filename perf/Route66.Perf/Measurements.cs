using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
using System.Text.Json;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Receiving;

namespace Route66.Perf;

// RabbitMQ emits one operation per confirmation. Service Bus emits one per contiguous SDK batch.
internal sealed class SendObservation(Attempt[] attempts, int first, int end)
{
    private int _next = first;
    public static readonly AsyncLocal<SendObservation?> Current = new();
    public double? Milliseconds { get; set; }

    public void Confirm(Activity operation)
    {
        if (operation.Status == ActivityStatusCode.Error || operation.GetTagItem("messaging.operation.type") is not "send") return;
        long tick = Stopwatch.GetTimestamp();
        int count = operation.GetTagItem("messaging.batch.message_count") as int? ?? 1;
        for (int i = 0; i < count && _next < end; i++) attempts[_next++].Acknowledged = tick;
    }
}

internal sealed class Connections : EventListener
{
    public long Attempts, Failures;

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name == "System.Net.Sockets") EnableEvents(eventSource, EventLevel.Informational);
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (eventData.EventName == "ConnectStart") Interlocked.Increment(ref Attempts);
        if (eventData.EventName == "ConnectFailed") Interlocked.Increment(ref Failures);
    }
}

internal sealed class Measurements : IDisposable
{
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly StreamWriter _samples;
    private readonly Timer _timer;
    private readonly MeterListener _listener = new();
    private readonly Dictionary<string, Metric> _metrics = new();
    private readonly string _path;
    private readonly Connections _connections = new();
    private readonly long _start;
    private readonly TimeSpan _cpuStart;
    private Exception? _failure;
    private readonly List<HeapSample> _heapChecks = [];
    public IReceiverProbe[] Receivers { get; set; } = [];

    private sealed record HeapSample(long Collection, long RetainedBytes, long AllocatedBytes);

    // Opt-in diagnostic only. Keep the same provider, ledger and connections alive at
    // both checkpoints and keep all forced collections outside measured traffic.
    public async Task CheckHeapAsync(CancellationToken token)
    {
        while (Receivers.Any(r => r.ActiveCallbacks != 0)) await Task.Delay(10, token);
        token.ThrowIfCancellationRequested();
        lock (_samples)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            var memory = GC.GetGCMemoryInfo(GCKind.FullBlocking);
            _heapChecks.Add(new HeapSample(memory.Index, memory.HeapSizeBytes - memory.FragmentedBytes,
                GC.GetTotalAllocatedBytes(precise: true)));
        }
    }

    private sealed class Metric
    {
        public long Samples { get; set; }
        public double Sum { get; set; }
        public double Maximum { get; set; }
    }

    public Measurements(string directory, string role)
    {
        _path = Path.Combine(directory, role + "-" + Environment.ProcessId);
        _start = Stopwatch.GetTimestamp();
        _cpuStart = _process.TotalProcessorTime;
        _samples = new StreamWriter(_path + ".jsonl") { AutoFlush = true };
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == Route66Telemetry.MeterName) listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((i, value, _, _) => Add(i, value));
        _listener.SetMeasurementEventCallback<int>((i, value, _, _) => Add(i, value));
        _listener.SetMeasurementEventCallback<double>((i, value, _, _) => Add(i, value));
        _listener.Start();
        _timer = new Timer(_ =>
        {
            lock (_samples)
            {
                try { Sample(); }
                catch (Exception error) { _failure = error; }
            }
        }, null, TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    private void Add(Instrument instrument, double value)
    {
        if (instrument.Name == "route66.admission.wait.duration" && SendObservation.Current.Value is { } current)
            current.Milliseconds = (current.Milliseconds ?? 0d) + value * 1000;
        lock (_metrics)
        {
            if (!_metrics.TryGetValue(instrument.Name, out var metric))
                _metrics.Add(instrument.Name, metric = new Metric());
            metric.Samples++;
            metric.Sum += value;
            metric.Maximum = Math.Max(metric.Maximum, instrument is UpDownCounter<long> or UpDownCounter<int> ? metric.Sum : value);
        }
    }

    private void Sample()
    {
        _listener.RecordObservableInstruments();
        _process.Refresh();
        var memory = GC.GetGCMemoryInfo();
        var sample = new
        {
            tick = Stopwatch.GetTimestamp(),
            cpuMs = _process.TotalProcessorTime.TotalMilliseconds,
            residentBytes = _process.WorkingSet64,
            connectionAttempts = _connections.Attempts,
            connectionFailures = _connections.Failures,
            activeCallbacks = Receivers.Sum(r => r.ActiveCallbacks),
            generation = memory.Generation,
            collection = memory.Index,
            fullCollections = GC.CollectionCount(GC.MaxGeneration),
            liveBytesAfterGC = memory.HeapSizeBytes - memory.FragmentedBytes,
            managedBytes = GC.GetTotalMemory(false)
        };
        _samples.WriteLine(JsonSerializer.Serialize(sample));
    }

    public void Dispose()
    {
        _timer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Sample();
        _connections.Dispose();
        _listener.Dispose();
        _samples.Dispose();
        lock (_metrics) File.WriteAllText(_path + ".metrics.json", JsonSerializer.Serialize(_metrics));
        File.WriteAllText(_path + ".resources.json", JsonSerializer.Serialize(new
        {
            elapsed = Stopwatch.GetElapsedTime(_start).TotalSeconds,
            cpuMs = (_process.TotalProcessorTime - _cpuStart).TotalMilliseconds,
            connectionAttempts = _connections.Attempts,
            connectionFailures = _connections.Failures,
            heapChecks = _heapChecks,
            peakWorkingSet = _process.PeakWorkingSet64
        }));
        _process.Dispose();
        if (_failure != null) throw new InvalidDataException("Process sampling failed.", _failure);
    }
}
