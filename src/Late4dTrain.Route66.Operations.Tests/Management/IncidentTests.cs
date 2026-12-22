using System.Security.Claims;
using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Inbox;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Operations.Recovery;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recovery;
using Late4dTrain.Route66.Recovery.MongoDb;
using Late4dTrain.Route66.Recovery.PostgreSql;
using Late4dTrain.Route66.Recovery.SqlServer;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Late4dTrain.Route66.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Driver;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Operations.Tests.Management;

public class IncidentTests
{
    [SkippableTheory]
    [Trait("Category", "Integration")]
    [InlineAutoData("ROUTE66_POSTGRESQL_CONNECTION_STRING")]
    [InlineAutoData("ROUTE66_SQLSERVER_CONNECTION_STRING")]
    [InlineAutoData("ROUTE66_MONGODB_CONNECTION_STRING")]
    public Task AuthorizedResumeSurvivesRestartAndPreservesEndpointIsolation(string variable, Guid id)
    {
        Skip.If(string.IsNullOrWhiteSpace(SqlTestDatabase.Settings(variable)), "Configure a disposable recovery store.");
        return ExerciseAsync(variable, id);
    }

    [Theory]
    [AutoData]
    public Task OnlyTheBoardResumesAfterRestart(Guid id) => ExerciseAsync(null, id);

    private async Task ExerciseAsync(string? variable, Guid id)
    {
        await using var scenario = new Incident(id, variable);
        this.Given(_ => scenario.GivenOnlyTheBoardFailed())
            .When(_ => scenario.WhenAnOperatorPreviewsAndRequestsResume())
            .Then(_ => scenario.ThenOneAuditedTransitionSurvivesRestart())
            .And(_ => scenario.AndOnlyTheOriginalBoardEffectRuns())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task CancellationAfterTheConditionalWriteRetainsTheDecision(Guid id)
    {
        using var disconnected = new CancellationTokenSource();
        var store = new LostReplyStore();
        await using var incident = new Incident(id, store: store);
        await incident.GivenOnlyTheBoardFailed();
        store.LoseNextReply = true;
        store.AfterCommit = disconnected.Cancel;
        await Assert.ThrowsAsync<OperationCanceledException>(() => incident.ResumeAsync(disconnected.Token));
        var accepted = await incident.ResumeAsync();
        var stored = (await incident.Worker.PreviewAsync(incident.Item.RecordId)).ShouldNotBeNull();
        var audit = stored.Audit.ShouldHaveSingleItem();
        audit.OperatorId.ShouldBe("on-call");
        audit.Revision.ShouldBe(accepted.Revision);
    }

    [Theory]
    [AutoData]
    public async Task AnAmbiguousCommitIsResolvedUsingTheSavedDecision(Guid id)
    {
        var store = new LostReplyStore();
        await using var incident = new Incident(id, store: store);
        await incident.GivenOnlyTheBoardFailed();
        store.LoseNextReply = true;
        await incident.WhenAnOperatorPreviewsAndRequestsResume();
        store.Lost.ShouldBe(1);
        await incident.ThenOneAuditedTransitionSurvivesRestart();
        await incident.AndOnlyTheOriginalBoardEffectRuns();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task ConcurrentRepairsCanPersistOnlyOneDecision(bool identical, Guid id)
    {
        var store = new LostReplyStore();
        await using var incident = new Incident(id, store: store);
        await incident.GivenOnlyTheBoardFailed();
        var target = incident.Item;
        // Both callers must have inspected the original revision before either conditional write.
        var bothReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        store.BeforeCommit = () =>
        {
            if (Interlocked.Increment(ref attempts) == 2) bothReady.TrySetResult();
            return bothReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        };
        var decisions = new AcceptedResume?[2];
        var failures = await Task.WhenAll(Enumerable.Range(0, 2).Select(number => Record.ExceptionAsync(async () =>
        {
            decisions[number] = await incident.Management.ResumeAsync(Incident.Operator, Incident.Owner, Incident.Board,
                target.RecordId, target.Revision, identical ? "repair" : "repair-" + number, Incident.Reason);
        })));
        attempts.ShouldBe(2);
        failures.Count(error => error is null).ShouldBe(identical ? 2 : 1);
        if (!identical)
            failures.Single(error => error is not null).ShouldBeOfType<ManagementException>().Failure.ShouldBe(ManagementFailure.Conflict);
        var audit = (await incident.Worker.PreviewAsync(target.RecordId)).ShouldNotBeNull().Audit.ShouldHaveSingleItem();
        foreach (var decision in decisions.OfType<AcceptedResume>())
            decision.Revision.ShouldBe(audit.Revision);
    }

    internal sealed class LostReplyStore : IRecoveryStore, IRecoveryEndpointQuery
    {
        private readonly InMemoryRecoveryStore _inner = new();
        // Simulate a durable provider whose first conditional resume acknowledgement is lost.
        public bool IsDurable => true;
        public bool LoseNextReply { get; set; }
        public Func<Task>? BeforeCommit { get; set; }
        public Action? AfterCommit { get; set; }
        public int Lost { get; private set; }
        public bool Offline { get; set; }
        public Task<IReadOnlyList<RecoveryIndex>> ScanQuarantinedAsync(string owner, string endpointId, string? after,
            int limit, CancellationToken token) =>
            Offline ? throw new IOException("private store details") :
            _inner.ScanQuarantinedAsync(owner, endpointId, after, limit, token);
        public Task InitializeAsync(CancellationToken token) => _inner.InitializeAsync(token);
        public Task<RecoveryRow?> FindAsync(string owner, string key, CancellationToken token) => _inner.FindAsync(owner, key, token);
        public Task<RecoveryRow?> FindEndpointAsync(string owner, string endpointId, string key, string? revision,
            CancellationToken token) => _inner.FindEndpointAsync(owner, endpointId, key, revision, token);
        public Task<IReadOnlyList<RecoveryIndex>> ScanAsync(string owner, RecoveryScan scan, long now, string? after,
            int limit, CancellationToken token) => _inner.ScanAsync(owner, scan, now, after, limit, token);
        public Task<bool> TryPurgeAsync(string owner, string key, string revision, long now, CancellationToken token) =>
            _inner.TryPurgeAsync(owner, key, revision, now, token);

        public async Task<bool> TryWriteAsync(RecoveryRow row, string? expectedRevision, long? leaseCutoff, CancellationToken token)
        {
            if (BeforeCommit is not null) await BeforeCommit();
            var saved = await _inner.TryWriteAsync(row, expectedRevision, leaseCutoff, token);
            if (!saved || !LoseNextReply || row.Status != RecoveryStatus.Pending) return saved;
            LoseNextReply = false;
            Lost++;
            AfterCommit?.Invoke();
            throw new IOException("Lost acknowledgement");
        }
    }
}

internal sealed class Incident(Guid id, string? variable = null, IRecoveryStore? store = null) : IAsyncDisposable
{
    public const string Owner = "orders";
    public const string Board = "order-board";
    public const string Notifications = "notifications";
    public const string Reason = "Projection restored";
    public const string Operation = "incident-42";
    public static readonly ClaimsPrincipal Operator = Caller("on-call", ManagementPermission.Inspect, ManagementPermission.Resume);
    private readonly InMemoryInboxStore _inbox = new();
    private readonly IRecoveryStore _store = store ?? new InMemoryRecoveryStore();
    private readonly FakeTimeProvider _clock = new();
    private readonly Subscriber _board = new() { Unavailable = true };
    private readonly Subscriber _notifications = new();
    private MongoClient? _mongo;
    private ServiceProvider _host = null!;
    private AcceptedResume _accepted = null!;
    public ManagedWork Item { get; private set; } = null!;
    public RecoveryDispatcher Worker => _host.GetRequiredService<RecoveryDispatcher>();
    public Route66Management Management { get; private set; } = null!;
    private BrokerEndpoint Endpoint(string name) => _host.GetServices<BrokerEndpoint>().Single(e => e.Id == name);

    public static ClaimsPrincipal Caller(string actor, params ManagementPermission[] permissions) =>
        new(new ClaimsIdentity(permissions.Select(p => new Claim("grant", $"{Owner}/{Board}/{p}"))
            .Append(new Claim(ClaimTypes.NameIdentifier, actor)), "synthetic"));

    public static ValueTask<string?> Authorize(ClaimsPrincipal caller, string owner, string endpoint,
        ManagementPermission permission, CancellationToken token) =>
        ValueTask.FromResult(caller.HasClaim("grant", $"{owner}/{endpoint}/{permission}")
            ? caller.FindFirst(ClaimTypes.NameIdentifier)?.Value : null);

    private sealed record Placed(string Customer) : IEvent;

    private sealed class Subscriber : IEventHandler<Placed>
    {
        public bool Unavailable { get; set; }
        public List<string> Effects { get; } = new();

        public Task HandleAsync(IMessageContext<Placed> context, CancellationToken token)
        {
            if (Unavailable) throw new IOException("private dependency details");
            Effects.Add(context.MessageId);
            return Task.CompletedTask;
        }
    }

    private IRecoveryStore Store()
    {
        if (variable is null) return _store;
        var settings = Environment.GetEnvironmentVariable(variable)!;
        return variable switch
        {
            "ROUTE66_SQLSERVER_CONNECTION_STRING" => new SqlServerRecoveryStore(SqlTestDatabase.Connect),
            "ROUTE66_POSTGRESQL_CONNECTION_STRING" => new PostgreSqlRecoveryStore(settings),
            _ => new MongoDbRecoveryStore((_mongo ??= new MongoClient(settings)).GetDatabase("route66_tests"))
        };
    }

    private async Task StartAsync()
    {
        var current = Store();
        await current.InitializeAsync(default);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddKeyedSingleton<IEventHandler<Placed>>(Board, _board);
        services.AddKeyedSingleton<IEventHandler<Placed>>(Notifications, _notifications);
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri($"urn:orders:{id:N}");
            routes.RegisterEndpoint(Board, [typeof(Placed)]);
            routes.RegisterEndpoint(Notifications, [typeof(Placed)]);
            routes.UseInbox(o => o.UseStore(_inbox));
            routes.UseRecovery(options =>
            {
                if (current is InMemoryRecoveryStore memory) options.UseInMemoryStoreForTests(memory);
                else options.UseStore(current);
                options.Policy.MaxAttempts = 1;
                options.Policy.JitterRatio = 0;
                options.Policy.InitialDelay = TimeSpan.FromSeconds(1);
            });
        });
        foreach (var name in new[] { Board, Notifications })
        {
            services.AddSingleton(sp => new BrokerEndpoint(name, name, new ReceivedMessageProcessor(
                new Dictionary<string, Type> { ["placed"] = typeof(Placed) }, new SystemTextJsonMessageSerializer(),
                sp.GetRequiredService<HandlerRunner>(), null, null, null, null, [typeof(Placed)], sp.GetEventEndpoint(name))));
        }
        _host = services.BuildServiceProvider(validateScopes: true);
        Management = new Route66Management([new RecoveryManagementEndpoint(Owner, Board, Worker),
            new RecoveryManagementEndpoint(Owner, Notifications, Worker)], Authorize, allowResume: true);
    }

    private MessageEnvelope Input(string messageId) => new(messageId, "urn:publisher", "placed", _clock.GetUtcNow(),
        "application/json", "private conversation", null, JsonSerializer.SerializeToUtf8Bytes(new Placed("private customer")));

    public async Task ImportAsync(string endpoint, string messageId)
    {
        var envelope = Input(messageId);
        await Worker.ImportAsync(Endpoint(endpoint), envelope, "private reference", envelope.Data);
    }

    public async Task GivenOnlyTheBoardFailed()
    {
        await StartAsync();
        var input = Input(id.ToString());
        (await Worker.ProcessAsync(Endpoint(Board), input)).IsHandled.ShouldBeTrue();
        (await Worker.ProcessAsync(Endpoint(Notifications), input)).IsHandled.ShouldBeTrue();
        _clock.Advance(TimeSpan.FromSeconds(2));
        (await Worker.DrainAsync()).ShouldBe(1);
        _notifications.Effects.ShouldHaveSingleItem().ShouldBe(input.Id);
        _board.Effects.ShouldBeEmpty();
        Item = (await Management.ListFailedAsync(Operator, Owner, Board)).Items.ShouldHaveSingleItem();
        Item.State.ShouldBe("Quarantined");
        Item.CanResume.ShouldBeTrue();
        Item.Attempts.ShouldBe(1);
    }

    public Task<AcceptedResume> ResumeAsync(CancellationToken token = default) =>
        Management.ResumeAsync(Operator, Owner, Board, Item.RecordId, Item.Revision, Operation, Reason, token);

    public async Task WhenAnOperatorPreviewsAndRequestsResume()
    {
        var preview = await Management.PreviewAsync(Operator, Owner, Board, Item.RecordId);
        preview.Revision.ShouldBe(Item.Revision);
        JsonSerializer.Serialize(preview).ShouldNotContain("private");
        _board.Unavailable = false;
        _accepted = await ResumeAsync();
        _accepted.RecordId.ShouldBe(Item.RecordId);
        _board.Effects.ShouldBeEmpty();
    }

    public async Task ThenOneAuditedTransitionSurvivesRestart()
    {
        await _host.DisposeAsync();
        await StartAsync();
        (await ResumeAsync()).Revision.ShouldBe(_accepted.Revision);
        var pending = (await Worker.PreviewAsync(Item.RecordId)).ShouldNotBeNull();
        pending.Status.ShouldBe(RecoveryStatus.Pending);
        var audit = pending.Audit.ShouldHaveSingleItem();
        audit.OperatorId.ShouldBe("on-call");
        audit.PreviousRevision.ShouldBe(Item.Revision);
        audit.OperationId.ShouldBe(Operation);
        audit.Reason.ShouldBe(Reason);
        _board.Effects.ShouldBeEmpty();
    }

    public async Task AndOnlyTheOriginalBoardEffectRuns()
    {
        (await Worker.DrainAsync()).ShouldBe(1);
        var complete = await Management.PreviewAsync(Operator, Owner, Board, Item.RecordId);
        complete.State.ShouldBe("Completed");
        complete.CanResume.ShouldBeFalse();
        (await ResumeAsync()).Revision.ShouldBe(_accepted.Revision);
        (await Worker.DrainAsync()).ShouldBe(0);
        _board.Effects.ShouldHaveSingleItem().ShouldBe(id.ToString());
        _notifications.Effects.ShouldHaveSingleItem().ShouldBe(id.ToString());
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
        _mongo?.Dispose();
    }
}
