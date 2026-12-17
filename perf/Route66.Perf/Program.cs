using System.Diagnostics;
using System.Text.Json;

namespace Route66.Perf;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            if (args is ["--consumer", "--external"])
            {
                var worker = JsonSerializer.Deserialize<Consumer>(await Console.In.ReadLineAsync() ?? "")!;
                await worker.RunAsync(stop.Token);
                return 0;
            }
            Workload plan;
            string directory;
            try { (plan, directory) = Workload.Parse(args); }
            catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }
            return await RunAsync(plan, directory, stop.Token);
        }
        catch (Exception error)
        {
            // SDK exceptions can include credentials, addresses and user data.
            Console.Error.WriteLine($"Driver stopped ({error.GetType().Name}).");
            return 2;
        }
    }

    public static async Task<int> RunAsync(Workload plan, string directory, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        Console.WriteLine(plan.RunId);
        using var ledger = new Ledger(plan, directory, create: true);
        Report.Manifest(plan, directory);
        List<Process> consumers = [];
        List<string> errors = [];
        Producer? producer = null;
        double? cpuMs = null;
        try
        {
            if (!plan.Direct)
                for (int i = 0; i < plan.Replicas; i++)
                    consumers.Add(await new Consumer(plan, directory, i).StartAsync(token));

            using var metrics = new Measurements(directory, "producer");
            await using var provider = Topology.Build(plan, ledger);
            await using var workers = plan.Direct ? new Workers(plan, provider, directory, 0) : null;
            if (workers != null) await workers.StartAsync(token);
            producer = new Producer(plan, provider);
            if (plan.Warmup > 0)
            {
                await producer.RunAsync(token, warming: true);
                await ledger.DrainAsync(producer.Attempts, plan.Count, plan.Warmup, consumers, token);
                if (producer.Attempts.Skip(plan.Count).Any(a => a.Status != Outcome.Confirmed))
                    throw new InvalidDataException();
            }

            using var self = Process.GetCurrentProcess();
            double Cpu() => self.TotalProcessorTime.TotalMilliseconds + consumers.Sum(c => c.TotalProcessorTime.TotalMilliseconds);
            if (plan.HeapCheck) await CheckHeapsAsync(metrics, consumers, plan.DrainSeconds, token);
            double initialCpu = Cpu();
            await Task.WhenAll(new Consumer(plan, directory, 0).InjectAsync(consumers, token), producer.RunAsync(token));
            await ledger.DrainAsync(producer.Attempts, 0, plan.Count, consumers, token);
            if (plan.Fault != "restart") cpuMs = Cpu() - initialCpu;
            if (plan.HeapCheck) await CheckHeapsAsync(metrics, consumers, plan.DrainSeconds, token);
        }
        catch (Exception error) { errors.Add(error.GetType().Name); }
        finally
        {
            try { await Task.WhenAll(consumers.Select(process => Consumer.StopAsync(process, plan.DrainSeconds))); }
            catch (Exception error) { errors.Add("Shutdown." + error.GetType().Name); }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try { await Topology.CleanupAsync(plan, timeout.Token); }
            catch (Exception error) { errors.Add("Cleanup." + error.GetType().Name); }
            using var storeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try { await Persistence.CleanupAsync(plan, storeTimeout.Token); }
            catch (Exception error) { errors.Add("StoreCleanup." + error.GetType().Name); }
        }
        if (ledger.Invalid != 0) errors.Add("InvalidSettlement");
        var attempts = producer?.Attempts ?? new Attempt[plan.Count];
        if (attempts.Length != plan.Count) Array.Resize(ref attempts, plan.Count);
        return Report.Write(plan, directory, attempts, ledger.Snapshot(), errors, cpuMs) ? 0 : 1;
    }

    private static async Task CheckHeapsAsync(Measurements producer, List<Process> consumers, int seconds, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        foreach (var child in consumers)
        {
            await child.StandardInput.WriteLineAsync("heap");
            if (await child.StandardOutput.ReadLineAsync(timeout.Token) != "sampled")
                throw new InvalidDataException("Missing consumer heap checkpoint.");
        }
        await producer.CheckHeapAsync(timeout.Token);
    }
}
