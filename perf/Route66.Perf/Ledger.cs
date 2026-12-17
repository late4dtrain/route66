using System.Diagnostics;
using System.Runtime.InteropServices;
using Late4dTrain.Route66.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace Route66.Perf;

// The manifest fixes the producer, input number, logical subscriber and effect slots before dispatch.
// All replicas use the same write-through file. A replacement process can resume after a worker crash.
internal sealed class Ledger : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Row
    {
        public long First, Second, Handler, Settled;
        public int Duplicates, FailedSettlements, Rejected, Replica;
    }

    private static readonly int Width = Marshal.SizeOf<Row>();
    private readonly Workload _plan;
    private readonly Mutex _lock;
    private readonly SafeFileHandle _file;
    private readonly ActivityListener _listener;
    private long _invalid;
    public long Invalid => Interlocked.Read(ref _invalid);

    public Ledger(Workload plan, string directory, bool create)
    {
        _plan = plan;
        _file = File.OpenHandle(Path.Combine(directory, "ledger.bin"), create ? FileMode.CreateNew : FileMode.Open,
            FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.RandomAccess | FileOptions.WriteThrough);
        if (create) RandomAccess.SetLength(_file, (long)Width * (plan.Count + plan.Warmup) * plan.Subscribers);
        _lock = new Mutex(false, plan.RunId);
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Route66Telemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = RecordSettlement
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public void RecordEffect(int index, int subscriber, int replica, int slot = 0, bool completesHandler = false) =>
        Update(index, subscriber, row =>
        {
            ref long effect = ref (slot == 0 ? ref row.First : ref row.Second);
            if (effect != 0) row.Duplicates++;
            else
            {
                effect = Stopwatch.GetTimestamp();
                row.Replica = replica;
                if (completesHandler) row.Handler = effect;
            }
            return row;
        });

    public void RecordHandler(int index, int subscriber) =>
        Update(index, subscriber, row =>
        {
            if (row.Handler == 0) row.Handler = Stopwatch.GetTimestamp();
            return row;
        });

    private void RecordSettlement(Activity activity)
    {
        if (activity.Kind == ActivityKind.Producer) SendObservation.Current.Value?.Confirm(activity);
        if (activity.Kind != ActivityKind.Consumer || activity.GetTagItem("route66.settlement.operation") is not string op)
            return;
        try
        {
            string? endpoint = (activity.GetTagItem("messaging.destination.subscription.name") ??
                                activity.GetTagItem("messaging.destination.name")) as string;
            if (activity.GetTagItem("messaging.message.id") is not string id ||
                !int.TryParse(id.AsSpan(id.LastIndexOf('-') + 1), out var index) || id != _plan.Id(index) ||
                endpoint is null || !int.TryParse(endpoint.AsSpan(endpoint.LastIndexOf('-') + 1), out var subscriber) ||
                !endpoint.EndsWith(_plan.Queue(subscriber), StringComparison.Ordinal))
                throw new InvalidDataException();
            long now = Stopwatch.GetTimestamp();
            Update(index, subscriber, row =>
            {
                if (activity.GetTagItem("route66.settlement.outcome") is not "succeeded") row.FailedSettlements++;
                else if (op is "ack" or "complete")
                {
                    if (row.Settled == 0) row.Settled = now;
                }
                else row.Rejected++;
                return row;
            });
        }
        catch
        {
            // Observers must never interfere with a broker settlement.
            Interlocked.Increment(ref _invalid);
        }
    }

    private void Update(int index, int subscriber, Func<Row, Row> apply)
    {
        if ((uint)index >= _plan.Count + _plan.Warmup || (uint)subscriber >= _plan.Subscribers)
            throw new InvalidDataException();
        long offset = ((long)index * _plan.Subscribers + subscriber) * Width;
        try { _lock.WaitOne(); }
        catch (AbandonedMutexException) { } // a previous worker exited while holding the lock
        try
        {
            Span<byte> bytes = stackalloc byte[Width];
            if (RandomAccess.Read(_file, bytes, offset) != Width) throw new EndOfStreamException();
            var row = apply(MemoryMarshal.Read<Row>(bytes));
            MemoryMarshal.Write(bytes, in row);
            RandomAccess.Write(_file, bytes, offset);
        }
        finally { _lock.ReleaseMutex(); }
    }

    public async Task DrainAsync(Attempt[] attempts, int start, int count, List<Process> consumers, CancellationToken token)
    {
        // Revisit the first incomplete row. Memory and polling cost stay bounded during a long backlog.
        var timer = Stopwatch.StartNew();
        var buffer = new Row[512];
        int next = start * _plan.Subscribers, end = (start + count) * _plan.Subscribers;
        while (next < end)
        {
            token.ThrowIfCancellationRequested();
            int size = Math.Min(end - next, buffer.Length);
            Read(next, buffer.AsSpan(0, size));
            for (int i = 0; i < size; i++)
            {
                var row = buffer[i];
                var status = attempts[next / _plan.Subscribers].Status;
                if (status is Outcome.Confirmed or Outcome.Unknown or Outcome.Timeout &&
                    (!_plan.Direct && row.Settled == 0 || row.First == 0 || _plan.TwoEffects && row.Second == 0))
                {
                    if (consumers.Any(c => c.HasExited)) throw new InvalidOperationException();
                    if (timer.Elapsed.TotalSeconds > _plan.DrainSeconds) throw new TimeoutException();
                    await Task.Delay(50, token);
                    break;
                }
                next++;
            }
        }
    }

    public Row[] Snapshot()
    {
        var result = new Row[_plan.Count * _plan.Subscribers];
        Read(0, result);
        return result;
    }

    private void Read(int first, Span<Row> destination)
    {
        Span<byte> buffer = MemoryMarshal.AsBytes(destination);
        for (int i = 0; i < buffer.Length;)
        {
            int read = RandomAccess.Read(_file, buffer[i..], (long)first * Width + i);
            if (read == 0) throw new EndOfStreamException();
            i += read;
        }
    }

    public void Dispose()
    {
        _listener.Dispose();
        _file.Dispose();
        _lock.Dispose();
    }
}
