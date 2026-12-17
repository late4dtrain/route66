using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Messaging;
using RabbitMQ.Client;

namespace Route66.Perf;

internal static class Report
{
    public static void Manifest(Workload plan, string directory)
    {
        using var manifest = new StreamWriter(Path.Combine(directory, "manifest.jsonl"));
        for (int i = 0; i < plan.Count + plan.Warmup; i++)
            manifest.WriteLine(JsonSerializer.Serialize(new
            {
                producer = plan.Producer,
                id = plan.Id(i),
                warmup = i >= plan.Count,
                key = plan.StreamKey(i),
                sequence = plan.Sequence(i),
                subscribers = plan.Subscribers,
                effectsPerSubscriber = plan.TwoEffects ? 2 : 1,
                dueTicks = plan.Due(i >= plan.Count ? i - plan.Count : i)
            }));
    }

    public static bool Write(Workload plan, string directory, Attempt[] attempts, Ledger.Row[] rows, List<string> errors,
        double? cpuMs = null)
    {
        int expected = rows.Length * (plan.TwoEffects ? 2 : 1);
        int distinct = 0, missingConfirmed = 0, unsettled = 0, sequenceGaps = 0;
        long final = 0, start = attempts[0].Intended;
        long burstEnd = start + 3L * plan.StageSeconds * Stopwatch.Frequency, drained = burstEnd;
        using var results = new StreamWriter(Path.Combine(directory, "deliveries.jsonl"));
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            int index = i / plan.Subscribers;
            var attempt = attempts[index];
            if (row.First > 0)
            {
                distinct++;
                final = Math.Max(final, row.First);
                if (index >= plan.Keys)
                {
                    var previous = rows[i - plan.Keys * plan.Subscribers];
                    if (previous.First == 0 || previous.First > row.First) sequenceGaps++;
                }
            }
            else if (attempt.Status == Outcome.Confirmed) missingConfirmed++;
            if (plan.TwoEffects)
            {
                if (row.Second != 0)
                {
                    distinct++;
                    final = Math.Max(final, row.Second);
                }
                else if (attempt.Status == Outcome.Confirmed) missingConfirmed++;
            }
            if (!plan.Direct && attempt.Status == Outcome.Confirmed && row.Settled == 0) unsettled++;
            if (attempt.Intended < burstEnd)
                drained = Math.Max(drained, Math.Max(row.Settled, Math.Max(row.First, row.Second)));
            results.WriteLine(JsonSerializer.Serialize(new
            {
                id = plan.Id(index),
                subscriber = i % plan.Subscribers,
                row.Replica,
                attempt.Intended,
                attempt.Offered,
                attempt.Started,
                attempt.AdmissionMs,
                attempt.Acknowledged,
                attempt.Ended,
                outcome = attempt.Status.ToString(),
                attempt.Failure,
                row.First,
                row.Second,
                row.Handler,
                row.Settled,
                row.Duplicates,
                row.FailedSettlements,
                row.Rejected
            }));
        }

        bool passed = errors.Count == 0 && attempts.All(a => a.Status == Outcome.Confirmed) &&
            distinct == expected && unsettled == 0 && (!plan.Ordered || sequenceGaps == 0);
        var packages = new[] { typeof(MessageMetadata), typeof(ConnectionFactory), typeof(ServiceBusClient), typeof(Report),
                typeof(Microsoft.Data.SqlClient.SqlConnection), typeof(Npgsql.NpgsqlConnection), typeof(MongoDB.Driver.MongoClient),
                typeof(Azure.Data.Tables.TableClient), typeof(Late4dTrain.Route66.RabbitMq.RabbitMqReceiveLoop),
                typeof(Late4dTrain.Route66.AzureServiceBus.ServiceBusReceiveLoop) }
            .Select(t => t.Assembly).ToDictionary(a => a.GetName().Name!,
                a => a.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
        var resources = Directory.GetFiles(directory, "*.resources.json")
            .ToDictionary(path => Path.GetFileName(path), path => JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path)));
        string workFile = Path.Combine(directory, "work.jsonl");
        JsonElement? work = null;
        int skippedSamples = 0;
        if (File.Exists(workFile))
            foreach (string line in File.ReadLines(workFile))
                try { work = JsonSerializer.Deserialize<JsonElement>(line); }
                catch (JsonException) { skippedSamples++; }
        var summary = new
        {
            passed,
            errors,
            plan,
            packages,
            resources,
            cpuMsPerEffect = distinct > 0 && plan.Fault != "restart" ? cpuMs / distinct : (double?)null,
            connectionAttempts = resources.Values.Sum(r => r.GetProperty("connectionAttempts").GetInt64()),
            burstDrainSeconds = plan.StageSeconds > 0 && passed
                ? (drained - burstEnd) / (double)Stopwatch.Frequency : (double?)null,
            heap = plan.Profile == "soak" && plan.Count / plan.Rate >= 7200
                ? HeapWindows(directory, start, plan.Count / plan.Rate) : null,
            work,
            skippedSamples,
            indexes = plan.Store == "memory" ? null : plan.Receipt switch
            {
                "inbox" => "provider default primary and completed",
                "outbox" => "provider default primary, pending, completed, quarantine",
                _ => plan.Store == "azure_tables" ? "partition and row keys" : "provider default primary, unsent, due"
            },
            machine = new
            {
                RuntimeInformation.OSDescription,
                RuntimeInformation.FrameworkDescription,
                Environment.ProcessorCount,
                GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
                Stopwatch.Frequency,
                tracing = "Route66 all data, no export"
            },
            outcomes = attempts.GroupBy(x => x.Status).ToDictionary(g => g.Key.ToString(), g => g.Count()),
            failures = attempts.Where(x => x.Failure != null).GroupBy(x => x.Failure!).ToDictionary(g => g.Key, g => g.Count()),
            expected,
            distinct,
            missingConfirmed,
            unsettled,
            sequenceGaps,
            duplicates = rows.Sum(r => r.Duplicates),
            failedSettlements = rows.Sum(r => r.FailedSettlements),
            rejected = rows.Sum(r => r.Rejected),
            replicas = rows.Where(r => r.First > 0).GroupBy(r => r.Replica).ToDictionary(g => g.Key, g => g.Count()),
            effectsPerSecond = final <= start ? 0d : distinct * (double)Stopwatch.Frequency / (final - start),
            latencyMs = new
            {
                driverDelay = Distribution(attempts.Select(a => a.Started - a.Intended)),
                offerDelay = Distribution(attempts.Select(a => a.Offered - a.Intended)),
                publisherQueue = Distribution(attempts.Select(a => a.Started - a.Offered)),
                sendToAcknowledgement = Distribution(attempts.Where(a => a.Status == Outcome.Confirmed).Select(a => a.Acknowledged - a.Started)),
                sendToEffect = Distribution(rows.Select((r, i) => Math.Max(r.First, r.Second) - attempts[i / plan.Subscribers].Started)),
                brokerAcknowledgement = Distribution(attempts.Where(a => a.Status == Outcome.Confirmed).Select(a => a.Acknowledged - a.Intended)),
                confirmedCallReturn = Distribution(attempts.Where(a => a.Status == Outcome.Confirmed).Select(a => a.Ended - a.Intended)),
                handler = Distribution(rows.Select((r, i) => r.Handler - attempts[i / plan.Subscribers].Intended)),
                effect = Distribution(rows.Select((r, i) => Math.Max(r.First, r.Second) - attempts[i / plan.Subscribers].Intended)),
                settlement = Distribution(rows.Select((r, i) => r.Settled - attempts[i / plan.Subscribers].Intended))
            }
        };
        File.WriteAllText(Path.Combine(directory, "summary.json"),
            JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {distinct}/{expected} effects, {summary.effectsPerSecond:F1}/s");
        return passed;
    }

    private static object? Distribution(IEnumerable<long> durations)
    {
        var sorted = durations.Where(t => t > 0).Order().ToArray();
        double At(double q) => sorted[(int)Math.Ceiling(q * sorted.Length) - 1] * 1000d / Stopwatch.Frequency;
        return sorted.Length == 0 ? null : new { count = sorted.Length, p50 = At(.50), p95 = At(.95), p99 = At(.99) };
    }

    internal static Dictionary<string, object?> HeapWindows(string directory, long start, int seconds)
    {
        var result = new Dictionary<string, object?>();
        foreach (var file in Directory.GetFiles(directory, "*.jsonl"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (!name.StartsWith("producer-") && !name.StartsWith("consumer-")) continue;
            List<long> first = [], last = [];
            HashSet<int> initialCollections = [], finalCollections = [];
            foreach (string line in File.ReadLines(file))
            {
                using var sample = JsonDocument.Parse(line);
                var root = sample.RootElement;
                double elapsed = (root.GetProperty("tick").GetInt64() - start) / (double)Stopwatch.Frequency;
                long heap = root.GetProperty("liveBytesAfterGC").GetInt64();
                if (heap <= 0) continue;
                int full = root.GetProperty("fullCollections").GetInt32();
                if (elapsed is >= 120 and < 1020)
                {
                    first.Add(heap);
                    initialCollections.Add(full);
                }
                if (elapsed >= seconds - 900 && elapsed < seconds)
                {
                    last.Add(heap);
                    finalCollections.Add(full);
                }
            }
            // Missing data or a restarted process cannot demonstrate a stable two-hour heap.
            if (first.Count < 810 || last.Count < 810) { result[name] = null; continue; }
            first.Sort();
            last.Sort();
            long initial = first[first.Count / 2], final = last[last.Count / 2];
            result[name] = new
            {
                initial,
                final,
                initialSamples = first.Count,
                finalSamples = last.Count,
                fullCollectionsInBothWindows = initialCollections.Count > 1 && finalCollections.Count > 1,
                withinTolerance = final <= 1.1 * initial
            };
        }
        return result;
    }
}
