using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Late4dTrain.Route66.Messaging;

namespace Route66.Perf;

internal sealed record Workload
{
    public string RunId { get; init; } = $"perf{Guid.NewGuid():N}";
    public string Transport { get; init; } = "direct";
    public string BrokerVersion { get; init; } = "local";
    public string Revision { get; init; } = "assembly";
    public string Profile { get; init; } = "dispatch";
    public bool Command { get; init; }
    public bool Ordered { get; init; }
    public int Seed { get; init; } = 66;
    public int Count { get; init; } = 200;
    public int Warmup { get; init; }
    public bool HeapCheck { get; init; }
    public int Rate { get; init; } = 100;
    public int Payload { get; init; } = 1024;
    public int Subscribers { get; init; } = 1;
    public int Replicas { get; init; } = 1;
    public int Workers { get; init; } = 1;
    public int Publishers { get; init; } = 8;
    public int Keys { get; init; } = 32;
    public int Batch { get; init; } = 1;
    public int Pool { get; init; }
    public int Prefetch { get; init; }
    public int Inflight { get; init; }
    public int QueueLimit { get; init; } = 64;
    public int ArrivalQueue { get; init; }
    public int ArrivalCapacity => ArrivalQueue == 0 ? Math.Clamp(Rate / Batch, 64, 8192) : ArrivalQueue;
    public int AdmissionMs { get; init; } = 5000;
    public int RateLimit { get; init; }
    public int Burst { get; init; }
    public int BatchBytes { get; init; } = 1_048_576;
    public int SendTimeoutSeconds { get; init; } = 30;
    public int DrainSeconds { get; init; } = 60;
    public int SlowMs { get; init; }
    public string Receipt { get; init; } = "none";
    public string Store { get; init; } = "memory";
    public int Expired { get; init; }
    public int PageSize { get; init; } = 25;
    public int Pages { get; init; }
    public int StageSeconds { get; init; }
    public string Fault { get; init; } = "none";
    public int FaultSeconds { get; init; }
    public bool Cleanup => Profile == "cleanup";
    public bool TwoEffects => Profile is "persistence" or "cleanup" || Receipt != "none";
    public bool Direct => Transport == "direct";
    public string Producer => $"urn:route66:{RunId}";
    public string Owner => Direct ? Producer : $"urn:consumer:{RunId}";
    public string Queue(int subscriber) => $"{RunId}-{subscriber}";
    public string Id(int index) => $"{RunId}-{index}";
    // Warm-up rows occupy the tail of the ledger. Ordered traffic must continue on the
    // warmed sessions or an idle warm-up session can monopolise the only receiver.
    private int StreamPosition(int index) => index >= Count ? index - Count : Ordered ? index + Warmup : index;
    public int Key(int index) => (StreamPosition(index) + Seed) % Keys;
    public string StreamKey(int index) => (index >= Count && !Ordered ? "warm" : "k") + Key(index);
    public long Sequence(int index) => StreamPosition(index) / Keys + 1;
    public long Due(int index)
    {
        if (StageSeconds == 0) return (long)(index * (double)Stopwatch.Frequency / Rate);
        // Ramp at half then full rate, overload at double rate and recover at half for five windows.
        int half = Math.Max(1, Rate / 2), first = half * StageSeconds;
        int second = first + Rate * StageSeconds, third = second + 2 * Rate * StageSeconds;
        double seconds = index < first ? index / (double)half :
            index < second ? StageSeconds + (index - first) / (double)Rate :
            index < third ? 2 * StageSeconds + (index - second) / (2d * Rate) :
            3 * StageSeconds + (index - third) / (double)half;
        return (long)(seconds * Stopwatch.Frequency);
    }

    public MessageMetadata Metadata(int index) => MessageMetadata.FromSnapshot(Id(index), Id(index), null,
        new EventMetadata(DateTimeOffset.UtcNow, streamKey: StreamKey(index), sequence: Sequence(index)));

    public static string Connection(string dependency) =>
        Environment.GetEnvironmentVariable($"ROUTE66_{dependency.ToUpperInvariant()}_CONNECTION_STRING")
            is { Length: > 0 } value ? value : throw new InvalidOperationException("Missing dependency settings.");

    public static (Workload Plan, string Output) Parse(string[] args)
    {
        var options = new Dictionary<string, string>();
        for (int i = 0; i < args.Length; i++)
        {
            string key = args[i];
            bool flag = key is "--external" or "--ordered" or "--command" or "--hot" or "--heap-check";
            if (!key.StartsWith("--", StringComparison.Ordinal) || !flag && ++i >= args.Length ||
                !options.TryAdd(key, flag ? "true" : args[i]))
                throw new ArgumentException("Invalid or repeated option.");
        }

        string Get(string key, string fallback) => options.Remove("--" + key, out var value) ? value : fallback;
        int Number(string key, int fallback, int max, int min = 1)
        {
            var value = Get(key, fallback.ToString(CultureInfo.InvariantCulture));
            if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= min && n <= max)
                return n;
            throw new ArgumentException($"Check --{key} (range {min} to {max}).");
        }
        string profile = Get("profile", "dispatch");
        bool ordered = options.Remove("--ordered");
        int rate = Number("rate", 100, 100_000);
        int stage = profile == "overload" ? Number("duration", 60, 600) : 0;
        long count = stage != 0 ? stage * (Math.Max(1, rate / 2) * 6 + rate * 3) : profile == "soak"
            ? (long)Number("duration", 7200, 86400) * rate
            : Number("count", 200, 2_000_000);
        if (count > 2_000_000) throw new ArgumentException("Limit the workload to 2,000,000 measured inputs.");
        var plan = new Workload
        {
            Profile = profile,
            StageSeconds = stage,
            Fault = stage == 0 ? "none" : Get("fault", "none"),
            FaultSeconds = stage == 0 ? 0 : Number("fault-seconds", Math.Min(10, stage), stage),
            Transport = Get("transport", "direct"),
            BrokerVersion = Get("broker-version", "unspecified"),
            Revision = Get("revision", "assembly"),
            Seed = Number("seed", 66, 1_000_000, 0),
            Count = (int)count,
            Warmup = Number("warmup", 0, 100_000, 0),
            HeapCheck = options.Remove("--heap-check"),
            ArrivalQueue = Number("arrival-queue", 0, 65_536, 0),
            Rate = rate,
            Command = options.Remove("--command"),
            Ordered = ordered,
            Subscribers = Number("subscribers", 1, 3),
            Payload = Number("payload", 1024, 1_048_576),
            Workers = Number("workers", 1, 128),
            Publishers = Number("publishers", ordered ? 1 : 8, 256),
            Keys = options.Remove("--hot") ? 1 : Number("keys", 32, 100_000),
            Replicas = Number("replicas", 1, 4),
            SendTimeoutSeconds = Number("timeout", 30, 600),
            DrainSeconds = Number("drain", stage == 0 ? 60 : 300, 1800),
            SlowMs = Number("slow-ms", 0, 60_000, 0),
            Receipt = Get("receipt", profile == "cleanup" ? "inbox" : "none"),
            Store = Get("store", "memory"),
            Expired = profile == "cleanup" ? Number("expired", 500, 100_000) : 0,
            PageSize = profile == "cleanup" ? Number("page-size", 25, 10_000) : 25,
#if !BASELINE
            Pages = profile == "cleanup" ? Number("pages", 0, 1000, 0) : 0,
            Batch = Number("batch", 1, 100),
            Pool = Number("pool", 0, 256, 0),
            Prefetch = Number("prefetch", 0, ushort.MaxValue, 0),
            Inflight = Number("inflight", 0, 4096, 0),
            QueueLimit = Number("queue-limit", 64, 65_536, 0),
            AdmissionMs = Number("admission-ms", 5000, 60_000),
            RateLimit = Number("rate-limit", 0, 100_000, 0),
            Burst = Number("burst", 0, 100_000, 0),
            BatchBytes = Number("batch-bytes", 1_048_576, 16_777_216),
#endif
        };
        string output = Get("output", "artifacts/perf");
        bool external = options.Remove("--external");
        if (options.Count != 0 || profile is not ("dispatch" or "scaling" or "soak" or "cleanup" or "persistence" or "overload") ||
            plan.Fault is not ("none" or "pause" or "restart" or "interrupt" or "slow") ||
            plan.Receipt is not ("none" or "inbox" or "outbox" or "saga") ||
            plan.Store is not ("memory" or "sqlserver" or "postgresql" or "mongodb" or "azure_tables") ||
            plan.Transport is not ("direct" or "rabbitmq" or "servicebus") ||
            !Regex.IsMatch(plan.BrokerVersion, @"\A[A-Za-z0-9._-]{1,32}\z") ||
            plan.Revision != "assembly" && !Regex.IsMatch(plan.Revision, @"\A[0-9a-f]{7,64}\z"))
            throw new ArgumentException("Unknown or invalid option. See perf/README.md.");
        if (!plan.Direct && (!external || plan.BrokerVersion == "unspecified"))
            throw new ArgumentException("Broker runs require --external and --broker-version.");
        if (plan.Store != "memory" && !external)
            throw new ArgumentException("Store runs require --external.");
        if (plan.HeapCheck && (plan.Warmup == 0 || plan.Fault != "none"))
            throw new ArgumentException("Heap checks require warm-up and the same healthy processes at both checkpoints.");
        if (plan.Command && (plan.Subscribers > 1 || ordered) ||
            plan.Direct && plan.Fault is "pause" or "restart" or "interrupt" ||
            plan.Fault == "slow" && plan.SlowMs == 0 ||
            plan.Fault == "restart" && plan.Store == "memory" && plan.Receipt != "none" ||
            plan.Receipt == "none" && plan.Store != "memory" ||
            plan.Receipt != "none" && plan.Store == "memory" && plan.Replicas > 1 ||
            plan.Store == "azure_tables" && plan.Receipt != "saga" ||
            plan.Cleanup && plan.Receipt is not ("inbox" or "outbox") ||
            plan.Receipt == "saga" && (plan.Subscribers > 1 || plan.Command) ||
            (plan.RateLimit == 0) != (plan.Burst == 0) ||
            plan.Inflight == 0 && (plan.RateLimit > 0 || plan.QueueLimit != 64 || plan.AdmissionMs != 5000) ||
            plan.Batch == 1 && plan.BatchBytes != 1_048_576 ||
            plan.Direct && (plan.Replicas > 1 || plan.Inflight + plan.Prefetch > 0 || plan.Batch > 1) ||
            plan.Pool > 0 && plan.Transport != "rabbitmq" ||
            ordered && (plan.Publishers > 1 || plan.Transport != "servicebus" && (plan.Replicas > 1 || plan.Workers > 1)))
            throw new ArgumentException("Incompatible topology. See perf/README.md.");
        return (plan, Path.GetFullPath(Path.Combine(output, plan.RunId)));
    }
}
