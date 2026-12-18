using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Azure.Data.Tables;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Inbox;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.Sagas;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Driver;
using Npgsql;

namespace Route66.Perf;

[MessageType("perf.effect")]
internal sealed record Effect(int Index, int Subscriber, int Slot) : ICommand;

internal sealed class ApplyEffect(Ledger ledger, int replica) : ICommandHandler<Effect>
{
    public Task HandleAsync(IMessageContext<Effect> context, CancellationToken token)
    {
        var effect = context.Message;
        ledger.RecordEffect(effect.Index, effect.Subscriber, replica, effect.Slot);
        return Task.CompletedTask;
    }
}

internal sealed class Workflow(Subscriber subscriber) : IStartSagaHandler<Workflow.State, Notice>
{
    public sealed class State { }

    public async Task HandleAsync(ISagaContext<State, Notice> context, CancellationToken token)
    {
        await subscriber.HandleAsync(context, token);
        context.Finish();
    }
}

internal static class Persistence
{
    public static void Configure(Route66Builder routes, Workload plan)
    {
        string table = plan.RunId;
        string connection = plan.Store == "memory" ? "" : Workload.Connection(plan.Store);
        routes.UseDirect(d => d.Send<Effect>());
        switch (plan.Receipt)
        {
            case "inbox":
                routes.UseInbox(o =>
                {
                    if (plan.Command) o.For<Request>();
                    else o.For<Notice>();
                    if (plan.Cleanup)
                    {
                        o.CleanupInterval = o.Retention = TimeSpan.FromSeconds(1);
                        o.BatchSize = plan.PageSize;
#if !BASELINE
                        if (plan.Pages > 0) o.Cleanup = new CleanupOptions { PageSize = plan.PageSize, MaxPages = plan.Pages };
#endif
                    }
                    _ = (plan.Store switch
                    {
                        "sqlserver" => o.UseSqlServerStore(connection, s => s.TableName = table),
                        "postgresql" => o.UsePostgreSqlStore(connection, s => s.TableName = table),
                        "mongodb" => o.UseMongoDbStore(connection, s => { s.CollectionName = table; s.DatabaseName = "route66perf"; }),
                        _ => o.UseInMemoryStore()
                    }).EnsureCreated();
                });
                break;
            case "outbox":
                routes.UseOutbox(o =>
                {
                    if (plan.Command) o.For<Request>();
                    else o.For<Notice>();
                    if (plan.Cleanup)
                    {
                        o.PollInterval = o.Retention = TimeSpan.FromSeconds(1);
                        o.BatchSize = plan.PageSize;
#if !BASELINE
                        if (plan.Pages > 0) o.Cleanup = new CleanupOptions { PageSize = plan.PageSize, MaxPages = plan.Pages };
#endif
                    }
                    _ = (plan.Store switch
                    {
                        "sqlserver" => o.UseSqlServerStore(connection, s => s.TableName = table),
                        "postgresql" => o.UsePostgreSqlStore(connection, s => s.TableName = table),
                        "mongodb" => o.UseMongoDbStore(connection, s => { s.CollectionName = table; s.DatabaseName = "route66perf"; }),
                        _ => o.UseInMemoryStore()
                    }).EnsureCreated();
                });
                break;
            case "saga":
                routes.UseSagas(o =>
                {
                    var lifecycle = o.Add<Workflow, Workflow.State>().Named("perf").RetainCompletion(TimeSpan.FromHours(24));
                    if (!plan.Direct) lifecycle.Endpoint(plan.Queue(0));
                    lifecycle.StartsWith<Notice>(notice => notice.Index);
                    _ = (plan.Store switch
                    {
                        "sqlserver" => o.UseSqlServerStore(connection, s => s.TableName = table),
                        "postgresql" => o.UsePostgreSqlStore(connection, s => s.TableName = table),
                        "mongodb" => o.UseMongoDbStore(connection, s => { s.CollectionName = table; s.DatabaseName = "route66perf"; }),
                        "azure_tables" => o.UseAzureTableStorageStore(connection, s => s.TableName = table),
                        _ => o.UseInMemoryStore()
                    }).EnsureCreated();
                });
                break;
        }
    }

    // Creating receipts through the public store API also exercises each provider's own retention clock.
    public static async Task SeedAsync(Workload plan, IServiceProvider provider, CancellationToken token)
    {
        string owner = DeliveryIdentity.ConsumerKey(plan.Owner);
        var inbox = provider.GetService<IInboxStore>();
        var outbox = provider.GetService<IOutboxStore>();
        if (inbox != null) await inbox.InitializeAsync(token);
        if (outbox != null) await outbox.InitializeAsync(token);
        // A second owner and one scheduled child must both survive every catch-up page.
        for (int i = -1; i < plan.Expired; i++)
        {
            string id = DeliveryIdentity.ConsumerKey($"seed-{i}");
            string key = i < 0 ? DeliveryIdentity.ConsumerKey("foreign") : owner;
            if (inbox != null)
            {
                await using var tx = await inbox.BeginAsync(key, id, token);
                await tx!.CommitAsync(token);
            }
            else
            {
                await using var tx = await outbox!.BeginAsync(key, id, token);
                await tx!.CommitAsync(null, null, [], token);
            }
        }
        if (outbox != null)
        {
            // Exercise the separate non-expiring quarantine path under the same owner's purge.
            var isolated = DeliveryIdentity.ConsumerKey("quarantined");
            await using (var batch = await outbox.BeginAsync(owner, isolated, token))
                await batch!.CommitAsync("[]", null, [], token);
            var claim = await outbox.ClaimAsync(owner, isolated, TimeSpan.FromMinutes(1), token);
            if (claim is null || !await ((IOutboxRecoveryStore)outbox).TryFailAsync(
                claim, 0, "{}", Guid.NewGuid(), TimeSpan.Zero, token))
                throw new InvalidDataException();
            await using var pending = await outbox.BeginAsync(owner, DeliveryIdentity.ConsumerKey("pending"), token);
            var child = new OutboxSchedule(DeliveryIdentity.ConsumerKey("child"), "[]", DateTimeOffset.UtcNow.AddDays(7));
            await pending!.CommitAsync(null, null, [child], token);
        }
        await Task.Delay(TimeSpan.FromMilliseconds(1100), token);
    }

    public static async Task VerifyCleanupAsync(Workload plan, IServiceProvider provider, CancellationToken token)
    {
        string foreign = DeliveryIdentity.ConsumerKey("foreign"), id = DeliveryIdentity.ConsumerKey("seed--1");
        if (provider.GetService<IInboxStore>() is IInboxReceiptLookup inbox)
        {
            if (!await inbox.IsCommittedAsync(foreign, id, token)) throw new InvalidDataException();
            return;
        }
        var outbox = provider.GetRequiredService<IOutboxStore>();
        string owner = DeliveryIdentity.ConsumerKey(plan.Owner);
        var isolated = await ((IOutboxRecoveryStore)outbox).FindRecoveryAsync(
            owner, DeliveryIdentity.ConsumerKey("quarantined"), token);
        if (outbox is not IOutboxReceiptLookup lookup || outbox is not IProducerOutboxStore schedules ||
            isolated?.QuarantineRevision is null ||
            !await lookup.IsCommittedAsync(foreign, id, token) ||
            !await lookup.IsCommittedAsync(owner, DeliveryIdentity.ConsumerKey("pending"), token) ||
            !await schedules.CancelAsync(owner, DeliveryIdentity.ConsumerKey("child"), token))
            throw new InvalidDataException();
    }

    public static async Task CleanupAsync(Workload plan, CancellationToken token)
    {
        if (plan.Store == "memory") return;
        string connection = Workload.Connection(plan.Store);
        // Only the parent removes its own newly generated identifier. No user-supplied name enters DDL.
        if (plan.RunId.Length != 36 || !plan.RunId.StartsWith("perf", StringComparison.Ordinal) ||
            !Guid.TryParseExact(plan.RunId.AsSpan(4), "N", out _)) throw new InvalidDataException();
        switch (plan.Store)
        {
            case "mongodb":
                using (var client = new MongoClient(connection))
                    await client.GetDatabase("route66perf").DropCollectionAsync(plan.RunId, token);
                return;
            case "azure_tables":
                await new TableClient(connection, plan.RunId).DeleteAsync(token);
                return;
            default:
                bool sql = plan.Store == "sqlserver";
                await using (DbConnection db = sql ? new SqlConnection(connection) : new NpgsqlConnection(connection))
                {
                    await db.OpenAsync(token);
                    await using var cmd = db.CreateCommand();
                    cmd.CommandText = $"DROP TABLE IF EXISTS {(sql ? "dbo" : "public")}.{plan.RunId}";
                    await cmd.ExecuteNonQueryAsync(token);
                }
                break;
        }
    }
}

// Schema creation, dispatch, maintenance and stop run through the same hosted services as a normal application.
internal sealed class Workers(Workload plan, IServiceProvider provider, string directory, int replica) : IAsyncDisposable
{
    private readonly List<IHostedService> _started = [];
    private readonly CancellationTokenSource _stop = new();
    private Task _poll = Task.CompletedTask;

    public async Task StartAsync(CancellationToken token)
    {
        if (plan.Cleanup && replica == 0)
        {
            await Persistence.SeedAsync(plan, provider, token);
            await SampleAsync(token);
        }
        foreach (var worker in provider.GetServices<IHostedService>())
        {
            await worker.StartAsync(token);
            _started.Add(worker);
        }
        if (plan.Receipt != "none" && replica == 0) _poll = ObserveAsync(_stop.Token);
    }

    private async Task ObserveAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(token)) await SampleAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task SampleAsync(CancellationToken token)
    {
        foreach (var probe in provider.GetServices<IWorkProbe>())
        {
            var work = await probe.ReadAsync(DateTimeOffset.UtcNow, token);
            var worker = provider.GetServices<IWorkerProbe>().SingleOrDefault(p => p.Kind == probe.Kind)?.Read();
            var sample = new { tick = Stopwatch.GetTimestamp(), probe.Kind, work, worker };
            await File.AppendAllTextAsync(Path.Combine(directory, "work.jsonl"), JsonSerializer.Serialize(sample) + "\n", token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _stop.Dispose();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(plan.DrainSeconds));
        foreach (var worker in _started.AsEnumerable().Reverse()) await worker.StopAsync(timeout.Token);
        await _poll.WaitAsync(timeout.Token);
        if (plan.Receipt != "none" && replica == 0) await SampleAsync(timeout.Token);
        if (plan.Cleanup && replica == 0) await Persistence.VerifyCleanupAsync(plan, provider, timeout.Token);
    }
}
