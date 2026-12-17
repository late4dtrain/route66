using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Late4dTrain.Route66.AzureServiceBus;
using Late4dTrain.Route66.RabbitMq;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.DependencyInjection;

namespace Route66.Perf;

internal sealed record Consumer(Workload Plan, string Directory, int Replica)
{
    public async Task RunAsync(CancellationToken token)
    {
        using var ledger = new Ledger(Plan, Directory, create: false);
        using var metrics = new Measurements(Directory, $"consumer-{Replica}");
        await using var provider = Topology.Build(Plan, ledger, Replica);
        metrics.Receivers = provider.GetServices<IReceiverProbe>().ToArray();
        await using var workers = new Workers(Plan, provider, Directory, Replica);
        await workers.StartAsync(token);
        Console.WriteLine("ready");
        // The parent closes stdin to request drain. EOF also handles an unexpected parent exit.
        while (await Console.In.ReadLineAsync(token) is { } action)
        {
            if (action == "heap" && Plan.HeapCheck)
            {
                await metrics.CheckHeapAsync(token);
                Console.WriteLine("sampled");
                continue;
            }
            if (action is not ("pause" or "resume")) throw new InvalidOperationException();
            foreach (var loop in provider.GetServices<RabbitMqReceiveLoop>())
                await (action == "pause" ? loop.PauseAsync(token) : loop.StartAsync(token));
            foreach (var loop in provider.GetServices<ServiceBusReceiveLoop>())
                await (action == "pause" ? loop.PauseAsync(token) : loop.StartAsync(token));
        }
        if (ledger.Invalid != 0) throw new InvalidDataException();
    }

    public async Task InjectAsync(List<Process> consumers, CancellationToken token)
    {
        if (Plan.Fault is "none" or "slow") return;
        await Task.Delay(TimeSpan.FromSeconds(2 * Plan.StageSeconds), token);
        await File.WriteAllTextAsync(Path.Combine(Directory, "fault-start"), Stopwatch.GetTimestamp().ToString(), token);
        if (Plan.Fault == "restart")
        {
            // Kill only this driver's own first child. Its durable queue and ledger survive.
            var original = consumers[0];
            original.Kill();
            await original.WaitForExitAsync(token);
            await Task.Delay(TimeSpan.FromSeconds(Plan.FaultSeconds), token);
            consumers[0] = await StartAsync(token);
            original.Dispose();
        }
        else if (Plan.Fault == "pause")
        {
            foreach (var consumer in consumers) await consumer.StandardInput.WriteLineAsync("pause");
            await Task.Delay(TimeSpan.FromSeconds(Plan.FaultSeconds), token);
            foreach (var consumer in consumers) await consumer.StandardInput.WriteLineAsync("resume");
        }
        else
        {
            // An operator controls the test broker and must explicitly attest restoration.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(Plan.FaultSeconds + Plan.DrainSeconds));
            while (!File.Exists(Path.Combine(Directory, "broker-restored"))) await Task.Delay(100, timeout.Token);
        }
        await File.WriteAllTextAsync(Path.Combine(Directory, "fault-end"), Stopwatch.GetTimestamp().ToString(), token);
    }

    public async Task<Process> StartAsync(CancellationToken token)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { Assembly.GetExecutingAssembly().Location, "--consumer", "--external" },
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        var process = Process.Start(info) ?? throw new InvalidOperationException();
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(this));
            var ready = await process.StandardOutput.ReadLineAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(90), token);
            if (ready != "ready") throw new InvalidOperationException();
            return process;
        }
        catch
        {
            await TerminateAsync(process);
            process.Dispose();
            throw;
        }
    }

    public static async Task StopAsync(Process process, int seconds)
    {
        try
        {
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(seconds + 5));
            if (process.ExitCode != 0) throw new InvalidOperationException();
        }
        finally
        {
            await TerminateAsync(process);
            process.Dispose();
        }
    }

    private static async Task TerminateAsync(Process process)
    {
        if (process.HasExited) return;
        process.Kill();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }
}
