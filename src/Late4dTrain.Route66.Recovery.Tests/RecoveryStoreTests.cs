using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recovery.MongoDb;
using Late4dTrain.Route66.Recovery.PostgreSql;
using Late4dTrain.Route66.Recovery.SqlServer;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Late4dTrain.Route66.Testing;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Recovery.Tests;

public class RecoveryStoreTests
{
    [Theory]
    [InlineAutoData("")]
    [InlineAutoData("projection")]
    public void CustomStoresCanRoundTripRecoveryRecordsAsJson(string endpoint, Guid id)
    {
        var revision = id.ToString("N");
        var index = new RecoveryIndex("owner", "key", revision, RecoveryStatus.Quarantined, 0, endpoint);
        var row = new RecoveryRow("owner", "key", revision, index.Status, 0, "{}", endpoint);
        var restored = JsonSerializer.Deserialize<RecoveryRow>(JsonSerializer.Serialize(row)).ShouldNotBeNull();
        restored.Document.ShouldBe(row.Document);
        restored.EndpointId.ShouldBe(endpoint);
        restored.Revision.ShouldBe(revision);
        var metadata = JsonSerializer.Deserialize<RecoveryIndex>(JsonSerializer.Serialize(index)).ShouldNotBeNull();
        metadata.EndpointId.ShouldBe(endpoint);
        metadata.Revision.ShouldBe(revision);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(33)]
    public void CursorProtectionRejectsAnIncorrectSecretLength(int length) =>
        Assert.Throws<ArgumentException>(() => new RecoveryPolicy().UseCursorSigningKey(new byte[length]));

    [Theory]
    [InlineAutoData("route66.recovery.oldest_due")]
    [InlineAutoData("route66.recovery.operations")]
    public async Task ThrowingListenerCannotBlockRecovery(string instrument, Guid id)
    {
        var clock = new Clock();
        var projection = new Projection();
        await using var host = Build(new InMemoryRecoveryStore(), clock, projection);
        var worker = host.GetRequiredService<RecoveryDispatcher>();
        var endpoint = host.GetRequiredService<BrokerEndpoint>();
        using var listener = new Testing.ThrowingMeterListener(host.GetRequiredService<Route66Metrics>(), instrument);
        (await worker.ProcessAsync(endpoint, Input(id.ToString()))).IsHandled.ShouldBeTrue();
        projection.Error = null;
        clock.Advance(2);
        (await worker.DrainAsync()).ShouldBe(1);
        (await worker.DrainAsync()).ShouldBe(0);
        projection.Seen.ShouldHaveSingleItem().ShouldBe(id + ":placed");
        listener.ThenTheListenerRan();
    }

    [Theory]
    [InlineAutoData("source")]
    [InlineAutoData("message")]
    [InlineAutoData("correlation")]
    [InlineAutoData("causation")]
    public async Task InvalidIdentitiesCannotBecomeReplayableDuringImport(string field, Guid id)
    {
        var projection = new Projection { Error = null };
        await using var host = Build(new InMemoryRecoveryStore(), new Clock(), projection);
        var worker = host.GetRequiredService<RecoveryDispatcher>();
        var endpoint = host.GetRequiredService<BrokerEndpoint>();
        var source = Input(id.ToString());
        var malformed = new MessageEnvelope(field == "message" ? "\ud800" : source.Id,
            field == "source" ? "urn:\ud800" : source.Source, source.Type, source.Time, source.DataContentType,
            field == "correlation" ? " " : source.CorrelationId, field == "causation" ? "\n" : source.CausationId, source.Data);
        (await worker.ProcessAsync(endpoint, malformed)).IsHandled.ShouldBeFalse();
        projection.Seen.ShouldBeEmpty();
        await worker.ImportAsync(endpoint, malformed, "import", malformed.Data);
        var item = (await worker.ListQuarantinedAsync(endpoint.Id)).ShouldHaveSingleItem();
        item.CanResume.ShouldBeFalse();
        item.Contract.ShouldBeNull();
    }

    [Theory]
    [InlineAutoData("actor")]
    [InlineAutoData("operation")]
    [InlineAutoData("reason")]
    public async Task DirectResumeCannotPersistAnAuditWithInvalidText(string field, Guid id)
    {
        await using var host = Build(new InMemoryRecoveryStore(), new Clock(), new Projection());
        var worker = host.GetRequiredService<RecoveryDispatcher>();
        var endpoint = host.GetRequiredService<BrokerEndpoint>();
        var message = Input(id.ToString());
        await worker.ImportAsync(endpoint, message, "import", message.Data);
        var item = (await worker.ListQuarantinedAsync(endpoint.Id)).ShouldHaveSingleItem();
        await Assert.ThrowsAsync<ArgumentException>(() => worker.ResumeEndpointAsync(endpoint.Id,
            field == "actor" ? "\ud800" : "operator", item.Key, item.Revision,
            field == "operation" ? "\ud800" : "repair", field == "reason" ? "\ud800" : "dependency repaired"));
        (await worker.ListQuarantinedAsync(endpoint.Id)).ShouldHaveSingleItem().Audit.ShouldBeEmpty();
    }

    [Theory]
    [AutoData]
    public async Task ResumeOnALaggingReplicaCannotInvalidateTheOriginalDelivery(Guid id)
    {
        var store = new InMemoryRecoveryStore();
        var clock = new Clock();
        var projection = new Projection { Error = null };
        await using var first = Build(store, clock, projection);
        var endpoint = first.GetRequiredService<BrokerEndpoint>();
        var message = Input(id.ToString());
        await first.GetRequiredService<RecoveryDispatcher>().ImportAsync(endpoint, message, "import", message.Data);

        var replicaClock = new Clock();
        replicaClock.Advance(-5);
        await using var replica = Build(store, replicaClock, projection);
        var worker = replica.GetRequiredService<RecoveryDispatcher>();
        var item = (await worker.ListQuarantinedAsync(endpoint.Id)).ShouldHaveSingleItem();
        var decision = await worker.ResumeEndpointAsync(endpoint.Id, "operator", item.Key, item.Revision, "repair", "restored");
        var pending = (await worker.PreviewAsync(item.Key)).ShouldNotBeNull();
        pending.BlockedReason.ShouldBeNull();
        pending.Audit.ShouldHaveSingleItem().Revision.ShouldBe(decision.Revision);
        replicaClock.Advance(6);
        (await worker.DrainAsync()).ShouldBe(1);
        projection.Seen.ShouldHaveSingleItem().ShouldBe(id + ":placed");
    }

    [Theory]
    [AutoData]
    public Task InMemoryStorePreservesDeliveryAndFencesExpiredClaims(Guid id) => ExerciseAsync("memory", id);

    [SkippableTheory]
    [Trait("Category", "Integration")]
    [InlineAutoData("ROUTE66_POSTGRESQL_CONNECTION_STRING")]
    [InlineAutoData("ROUTE66_SQLSERVER_CONNECTION_STRING")]
    [InlineAutoData("ROUTE66_MONGODB_CONNECTION_STRING")]
    public async Task EndpointPagingUsesTheScopedStoreIndex(string variable, Guid id)
    {
        var settings = SqlTestDatabase.Settings(variable);
        Skip.If(string.IsNullOrWhiteSpace(settings), "Configure a disposable recovery store.");
        await using var scenario = new EndpointPageFixture(id, variable, settings!);
        this.Given(_ => scenario.GivenSparseQuarantines())
            .When(_ => scenario.WhenPagingAfterRestart())
            .Then(_ => scenario.ThenOnlyMatchingRowsWereRead())
            .And(_ => scenario.AndTheQueryUsedTheScopeIndex())
            .And(_ => scenario.AndMalformedKeysCannotBlockTheNextValidPage())
            .And(_ => scenario.AndEndpointMatchesAreExactBeforeLimitingReadingOrWriting())
            .And(_ => scenario.AndAPhysicalDuplicateCannotShadowAValidMongoKey())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task PagingStaysBoundedWhenTheIndexChanges(Guid id)
    {
        await using var scenario = new EndpointPageFixture(id);
        this.Given(_ => scenario.GivenSparseQuarantines())
            .When(_ => scenario.WhenPagingAfterRestart())
            .Then(_ => scenario.ThenOnlyMatchingRowsWereRead())
            .And(_ => scenario.AndAStalePageCannotHideLaterWork())
            .And(_ => scenario.AndMalformedKeysCannotBlockTheNextValidPage())
            .And(_ => scenario.AndEndpointMatchesAreExactBeforeLimitingReadingOrWriting())
            .BDDfy();
    }

    [SkippableTheory]
    [Trait("Category", "Integration")]
    [InlineAutoData("ROUTE66_POSTGRESQL_CONNECTION_STRING")]
    [InlineAutoData("ROUTE66_SQLSERVER_CONNECTION_STRING")]
    [InlineAutoData("ROUTE66_MONGODB_CONNECTION_STRING")]
    public Task HandoffSurvivesRestartAndOnlyTheCurrentLeaseCanFinish(string variable, Guid id)
    {
        Skip.If(string.IsNullOrWhiteSpace(SqlTestDatabase.Settings(variable)), "Configure a disposable recovery store.");
        return ExerciseAsync(variable, id);
    }

    private async Task ExerciseAsync(string variable, Guid id)
    {
        await using var scenario = new Scenario(variable, id);
        this.Given(_ => scenario.GivenTwoReplicasAndAnUnavailableProjection())
            .When(_ => scenario.WhenTheBrokerRedeliversAfterTheHandoff())
            .Then(_ => scenario.ThenOnlyTheFailedEndpointRetriesBeforeQuarantine())
            .And(_ => scenario.AndResumeIsConditionalIdempotentAndRetained())
            .And(_ => scenario.AndTwoClaimsAndALateWorkerAreFenced())
            .BDDfy();
    }

    internal class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(int seconds) => _now = _now.AddSeconds(seconds);
    }

    public sealed record Order(string Text) : IEvent;
    public sealed record Submit(int Quantity) : ICommand;

    internal sealed class Projection : IEventHandler<Order>, ICommandHandler<Submit>
    {
        public int Calls { get; private set; }
        public Exception? Error { get; set; } = new IOException("Dependency unavailable");
        public List<string> Seen { get; } = new();
        public List<Guid> Scopes { get; } = new();
        public Func<CancellationToken, Task>? OnDelivery { get; set; }

        public sealed class Scoped(Projection target) : IEventHandler<Order>, ICommandHandler<Submit>, IDisposable
        {
            private readonly Guid _id = Guid.NewGuid();

            public Task HandleAsync(IMessageContext<Order> context, CancellationToken token) => target.HandleAsync(context, token);
            public Task HandleAsync(IMessageContext<Submit> context, CancellationToken token) => target.HandleAsync(context, token);
            public void Dispose() => target.Scopes.Add(_id);
        }

        public Task HandleAsync(IMessageContext<Order> context, CancellationToken token) =>
            Handle(context.MessageId, context.Message.Text, token);

        public Task HandleAsync(IMessageContext<Submit> context, CancellationToken token) =>
            Handle(context.MessageId, context.Message.Quantity.ToString(), token);

        private Task Handle(string id, string text, CancellationToken token)
        {
            Calls++;
            if (OnDelivery is not null) return OnDelivery(token);
            if (Error is not null) throw Error;
            Seen.Add(id + ":" + text);
            return Task.CompletedTask;
        }
    }

    internal static MessageEnvelope Input(string id = "42", string contract = "order", byte[]? body = null) =>
        new(id, "urn:publisher", contract, DateTimeOffset.UtcNow, "application/json", "conversation", "parent",
            body ?? JsonSerializer.SerializeToUtf8Bytes(new Order("placed")), "trace", "state");

    internal static ServiceProvider Build(IRecoveryStore store, Clock clock, Projection projection,
        string source = "urn:shop", string? binding = "orders", bool retry = true,
        Func<Exception, bool>? predicate = null, Action<RecoveryPolicy>? configure = null, bool registerTwice = false,
        bool subscribe = true)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(projection);
        if (subscribe) services.AddScoped<IEventHandler<Order>, Projection.Scoped>();
        services.AddScoped<ICommandHandler<Submit>, Projection.Scoped>();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri(source);
            if (retry)
            {
                routes.UseRecoverability(local =>
                {
                    local.MaxRetries = 2;
                    local.InitialDelay = TimeSpan.Zero;
                    local.ShouldRetry = predicate;
                });
            }
            routes.UseRecovery(options =>
            {
                if (store is InMemoryRecoveryStore memory)
                    options.UseInMemoryStoreForTests(memory);
                else
                    options.UseStore(store);
                options.Policy.InitialDelay = TimeSpan.FromSeconds(1);
                options.Policy.JitterRatio = 0;
                options.Policy.MaxAttempts = 2;
                options.Policy.Retention = TimeSpan.FromSeconds(5);
                options.Policy.LeaseDuration = TimeSpan.FromSeconds(20);
                configure?.Invoke(options.Policy);
            });
        });
        if (binding is not null)
        {
            services.AddSingleton(sp => Endpoint(sp, binding));
            if (registerTwice) services.AddSingleton(sp => Endpoint(sp, "different"));
        }
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static BrokerEndpoint Endpoint(IServiceProvider sp, string binding) =>
        new("projection", binding, new ReceivedMessageProcessor(
            new Dictionary<string, Type> { ["order"] = typeof(Order), ["submit"] = typeof(Submit) },
            new SystemTextJsonMessageSerializer(), sp.GetRequiredService<HandlerRunner>()));

    private sealed class Scenario(string variable, Guid id) : IAsyncDisposable
    {
        private readonly Clock _clock = new();
        private readonly Projection _projection = new();
        private readonly InMemoryRecoveryStore _memory = new();
        private readonly string _consumer = $"urn:shop:{id:N}";
        private readonly byte[] _body = JsonSerializer.SerializeToUtf8Bytes(new Order(new string('a', 6000)));
        private MongoClient? _mongo;
        private IRecoveryStore _first = null!;
        private IRecoveryStore _second = null!;
        private ServiceProvider? _host;
        private RecoverySummary _quarantine = null!;
        private RecoveryDispatcher Worker => _host!.GetRequiredService<RecoveryDispatcher>();
        private BrokerEndpoint Endpoint => _host!.GetRequiredService<BrokerEndpoint>();

        private async Task<WorkSample> SampleAsync() =>
            (await _host!.GetRequiredService<IWorkProbe>().ReadAsync(_clock.GetUtcNow(), default)).ShouldNotBeNull();

        private IRecoveryStore Store()
        {
            if (variable == "memory") return _memory;
            var settings = Environment.GetEnvironmentVariable(variable)!;
            return variable switch
            {
                "ROUTE66_SQLSERVER_CONNECTION_STRING" => new SqlServerRecoveryStore(SqlTestDatabase.Connect),
                "ROUTE66_POSTGRESQL_CONNECTION_STRING" => new PostgreSqlRecoveryStore(settings),
                _ => new MongoDbRecoveryStore((_mongo ??= new MongoClient(settings)).GetDatabase("route66_tests"))
            };
        }

        public async Task GivenTwoReplicasAndAnUnavailableProjection()
        {
            _first = Store();
            _second = Store();
            await _first.InitializeAsync(default);
            _host = Build(_first, _clock, _projection, _consumer);
            (await Worker.ProcessAsync(Endpoint, Input(body: _body))).IsHandled.ShouldBeTrue();
            _projection.Calls.ShouldBe(3);
            _projection.Scopes.Count.ShouldBe(3);
            await _host.DisposeAsync();
            _host = null;
            await _second.InitializeAsync(default);
            _host = Build(_second, _clock, _projection, _consumer);
        }

        public async Task WhenTheBrokerRedeliversAfterTheHandoff()
        {
            var before = (await Worker.ListAsync()).ShouldHaveSingleItem();
            (await Worker.ProcessAsync(Endpoint, Input(body: _body))).IsHandled.ShouldBeTrue();
            var after = (await Worker.ListAsync()).ShouldHaveSingleItem();
            after.Revision.ShouldBe(before.Revision);
            after.Status.ShouldBe(RecoveryStatus.Pending);
            Array.Clear(_body);
            _projection.Calls.ShouldBe(3);
            (await Worker.DrainAsync()).ShouldBe(0);
        }

        public async Task ThenOnlyTheFailedEndpointRetriesBeforeQuarantine()
        {
            _clock.Advance(1);
            var due = await SampleAsync();
            due.Due.ShouldBe(1);
            due.OldestEligibleRetry.ShouldBe(_clock.GetUtcNow());
            var other = Build(_first, _clock, _projection, _consumer);
            await using (other)
            {
                var claims = await Task.WhenAll(Worker.DrainAsync(), other.GetRequiredService<RecoveryDispatcher>().DrainAsync());
                claims.Sum().ShouldBe(1);
            }
            _projection.Calls.ShouldBe(6);
            _clock.Advance(2);
            (await Worker.DrainAsync()).ShouldBe(1);
            _projection.Calls.ShouldBe(9);
            _projection.Scopes.Distinct().Count().ShouldBe(9);
            _quarantine = (await Worker.ListAsync()).ShouldHaveSingleItem();
            _quarantine.Status.ShouldBe(RecoveryStatus.Quarantined);
            (await SampleAsync()).Quarantined.ShouldBe(1);
            _quarantine.Attempts.ShouldBe(2);
            _clock.Advance(60);
            (await Worker.DrainAsync()).ShouldBe(0);
            _projection.Calls.ShouldBe(9);
        }

        public async Task AndResumeIsConditionalIdempotentAndRetained()
        {
            var key = _quarantine.Key;
            await Assert.ThrowsAsync<InvalidOperationException>(() => Worker.ResumeAsync(key, "old", "repair", "restored"));
            var revision = _quarantine.Revision;
            var audit = await Worker.ResumeAsync(key, revision, "repair", "restored");
            (await Worker.ResumeAsync(key, revision, "repair", "restored")).Revision.ShouldBe(audit.Revision);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Worker.ResumeAsync(key, revision, "repair", "different"));
            _projection.Error = null;
            (await Worker.DrainAsync()).ShouldBe(1);
            _projection.Seen.ShouldHaveSingleItem().ShouldBe("42:" + new string('a', 6000));
            var marker = (await Worker.PreviewAsync(key)).ShouldNotBeNull();
            marker.Status.ShouldBe(RecoveryStatus.Completed);
            marker.TotalAttempts.ShouldBe(3);
            marker.Audit.ShouldHaveSingleItem().Revision.ShouldBe(audit.Revision);
            (await Worker.ResumeAsync(key, revision, "repair", "restored")).Revision.ShouldBe(audit.Revision);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Worker.ResumeAsync(key, marker.Revision, "other", "again"));
            _clock.Advance(5);
            (await SampleAsync()).Expired.ShouldBe(1);
            await Worker.DrainAsync();
            (await SampleAsync()).Expired.ShouldBe(0);
            var worker = _host!.GetRequiredService<IWorkerProbe>().Read();
            worker.Purged.ShouldBe(1);
            worker.LastProgress.ShouldBe(_clock.GetUtcNow());
            (await Worker.PreviewAsync(key)).ShouldBeNull();
        }

        public async Task AndTwoClaimsAndALateWorkerAreFenced()
        {
            var owner = DeliveryIdentity.ConsumerKey(_consumer);
            var now = _clock.GetUtcNow().UtcDateTime.Ticks;
            RecoveryRow Row(string rev, long time) => new(owner, "test", rev, RecoveryStatus.Leased, time, "{}");
            (await _first.TryWriteAsync(Row("one", now), null, null, default)).ShouldBeTrue();
            (await _first.TryWriteAsync(Row("expired", now), "one", now, default)).ShouldBeFalse();
            var results = await Task.WhenAll(_first.TryWriteAsync(Row("two", now + 2), "one", null, default),
                _second.TryWriteAsync(Row("three", now + 2), "one", null, default));
            results.Count(x => x).ShouldBe(1);
            var winner = results[0] ? "two" : "three";
            (await _second.TryWriteAsync(Row("renewed", now + 3), winner, now + 1, default)).ShouldBeTrue();
            (await SampleAsync()).Leased.ShouldBe(1);
            (await _first.TryWriteAsync(Row("stale", now + 4), winner, now + 1, default)).ShouldBeFalse();
            (await _first.TryPurgeAsync(owner, "test", "renewed", now + 5, default)).ShouldBeFalse();
            var done = new RecoveryRow(owner, "test", "done", RecoveryStatus.Completed, now, "{}");
            (await _second.TryWriteAsync(done, "renewed", now + 2, default)).ShouldBeTrue();
            (await _first.TryPurgeAsync(owner, "test", "done", now, default)).ShouldBeTrue();
        }

        public async ValueTask DisposeAsync()
        {
            if (_host is not null) await _host.DisposeAsync();
            _mongo?.Dispose();
        }
    }
}
