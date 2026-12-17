using System.Data.Common;
using System.Text.Json;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recovery;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;

namespace Late4dTrain.Route66.Inbox.Tests.Fixtures;

// The application owns the projection, row lock and sequence check. Both the
// projection write and the receipt use the provider's active transaction.
internal sealed class OrderedProjectionFixture : TimeProvider, IAsyncDisposable
{
    private const string Board = "order-board";
    private const string Notifications = "notifications";
    private readonly bool _postgres;
    private readonly Func<DbConnection> _connect;
    private readonly string _table;
    private readonly Uri _source;
    private readonly InMemoryRecoveryStore _recovery = new();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(45));
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    private ServiceProvider _first = null!;
    private ServiceProvider _replica = null!;
    private bool _created;
    private CancellationToken Token => _timeout.Token;
    private RecoveryDispatcher Worker => _replica.GetRequiredService<RecoveryDispatcher>();
    public override DateTimeOffset GetUtcNow() => _now;

    public OrderedProjectionFixture(string variable, Guid id)
    {
        var settings = Environment.GetEnvironmentVariable(variable);
        Skip.If(string.IsNullOrWhiteSpace(settings), $"Set {variable} to test ordered projections.");
        _postgres = variable == RelationalInboxFixture.PostgreSql;
        _connect = _postgres ? () => new NpgsqlConnection(settings) : () => new SqlConnection(settings);
        _table = $"route66_seq_{id:N}";
        _source = new Uri($"urn:shop:{id:N}");
    }

    private sealed record Update(int Stream, int Version) : IEvent;

    private ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(this);
        services.AddRoute66(routes =>
        {
            routes.Source = _source;
            foreach (var endpoint in new[] { Board, Notifications })
            {
                routes.RegisterEndpoint(endpoint, [typeof(Update)]);
                services.AddKeyedScoped<IEventHandler<Update>>(endpoint, (sp, _) =>
                    new Projection(this, endpoint, sp.GetRequiredService<IInboxSession>()));
                services.AddSingleton(sp => new BrokerEndpoint(endpoint, "queue-" + endpoint,
                    new ReceivedMessageProcessor(new Dictionary<string, Type> { ["update"] = typeof(Update) },
                        new SystemTextJsonMessageSerializer(), sp.GetRequiredService<HandlerRunner>(),
                        null, null, null, null, [typeof(Update)], new EventEndpoint(endpoint))));
            }
            routes.UseInbox(options =>
            {
                options.For<Update>(Board);
                options.For<Update>(Notifications);
                if (_postgres) options.UsePostgreSqlStore(_connect).EnsureCreated();
                else options.UseSqlServerStore(_connect).EnsureCreated();
            });
            routes.UseRecovery(options =>
            {
                options.UseInMemoryStoreForTests(_recovery);
                options.Policy.MaxAttempts = 2;
                options.Policy.InitialDelay = options.Policy.MaxDelay = TimeSpan.FromSeconds(1);
                options.Policy.JitterRatio = 0;
            });
        });
        return services.BuildServiceProvider(validateScopes: true);
    }

    public async Task GivenTwoReplicasAndAnEnlistedProjection()
    {
        await ExecuteAsync($@"CREATE TABLE {_table} (
            projection_id int NOT NULL, stream_id int NOT NULL, applied int NOT NULL,
            effects int NOT NULL, stale int NOT NULL, PRIMARY KEY (projection_id, stream_id))", Token);
        _created = true;
        await ExecuteAsync($"INSERT INTO {_table} VALUES (1,1,0,0,0),(1,2,0,0,0),(1,3,0,0,0),(2,1,0,0,0)", Token);
        _first = Build();
        _replica = Build();
    }

    private async Task DeliverAsync(ServiceProvider provider, string endpoint, int stream, int version, string? id = null)
    {
        var name = $"order-{stream}";
        var envelope = new MessageEnvelope(id ?? $"{name}-{version}", "urn:orders", "update", _now,
            "application/json", name, null, JsonSerializer.SerializeToUtf8Bytes(new Update(stream, version)))
        {
            Event = new EventMetadata(_now, streamKey: name, sequence: version)
        };
        var receiver = provider.GetServices<BrokerEndpoint>().Single(e => e.Id == endpoint);
        (await provider.GetRequiredService<RecoveryDispatcher>().ProcessAsync(receiver, envelope, Token)).IsHandled.ShouldBeTrue();
    }

    public async Task WhenOneEndpointReceivesOneThenThree()
    {
        await DeliverAsync(_first, Board, 1, 1);
        await DeliverAsync(_first, Board, 1, 3);
        var gap = (await Worker.ListAsync(token: Token)).ShouldHaveSingleItem();
        gap.EndpointId.ShouldBe(Board);
        gap.ErrorCode.ShouldBe("sequence_gap");
        gap.Status.ShouldBe(RecoveryStatus.Pending);
        (await ReadAsync(1, 1)).ShouldBe((1, 1, 0));
    }

    public async Task ThenOtherKeysAndSubscribersContinueWhileThreeWaits()
    {
        for (var version = 1; version <= 3; version++)
            await DeliverAsync(_replica, Notifications, 1, version);
        await DeliverAsync(_first, Board, 2, 1);
        await DeliverAsync(_replica, Board, 2, 2);
        (await ReadAsync(2, 1)).ShouldBe((3, 3, 0));
        (await ReadAsync(1, 2)).ShouldBe((2, 2, 0));
        (await Worker.DrainAsync(Token)).ShouldBe(0);
    }

    public async Task AndTwoReplicasRaceThePredecessorAndReplay()
    {
        await Task.WhenAll(DeliverAsync(_first, Board, 1, 2), DeliverAsync(_replica, Board, 1, 2));
        _now = _now.AddSeconds(1);
        var claims = await Task.WhenAll(_first.GetRequiredService<RecoveryDispatcher>().DrainAsync(Token), Worker.DrainAsync(Token));
        claims.Sum().ShouldBe(1);
        (await Worker.ListAsync(token: Token)).Single().Status.ShouldBe(RecoveryStatus.Completed);

        // A distinct CloudEvent ID for an already applied version must pass the
        // receipt check and still be deliberately skipped by the projection.
        await DeliverAsync(_replica, Board, 1, 2, "older-update");
        (await ReadAsync(1, 1)).ShouldBe((3, 3, 1));
    }

    public async Task AndOnlyThePermanentGapNeedsRepair()
    {
        await DeliverAsync(_first, Board, 3, 2);
        for (var retry = 0; retry < 2; retry++)
        {
            _now = _now.AddSeconds(1);
            (await Worker.DrainAsync(Token)).ShouldBe(1);
        }
        var failure = (await Worker.ListAsync(token: Token)).Single(x => x.Status == RecoveryStatus.Quarantined);
        failure.ErrorCode.ShouldBe("sequence_gap");
        failure.Attempts.ShouldBe(2);
        (await ReadAsync(1, 3)).ShouldBe((0, 0, 0));

        // Four receipts for the board's first key, two for its second key,
        // three for notifications and none for the unresolved delivery.
        (await _replica.GetRequiredService<IInboxStore>().PurgeAsync(
            DeliveryIdentity.ConsumerKey(_source.OriginalString), TimeSpan.Zero, 20, Token)).ShouldBe(9);
    }

    private sealed class Projection(OrderedProjectionFixture fixture, string endpoint, IInboxSession session)
        : IEventHandler<Update>
    {
        public async Task HandleAsync(IMessageContext<Update> context, CancellationToken token)
        {
            var metadata = ((IMessageMetadataContext)context).Metadata;
            metadata.Endpoint.ShouldBe(endpoint);
            metadata.Event.StreamKey.ShouldBe($"order-{context.Message.Stream}");
            metadata.Event.Sequence.ShouldBe((long)context.Message.Version);
            await using var command = session.Connection.CreateCommand();
            command.Transaction = session.Transaction;
            Add(command, "@projection", endpoint == Board ? 1 : 2);
            Add(command, "@stream", context.Message.Stream);
            const string where = "WHERE projection_id=@projection AND stream_id=@stream";
            command.CommandText = fixture._postgres
                ? $"SELECT applied FROM {fixture._table} {where} FOR UPDATE"
                : $"SELECT applied FROM {fixture._table} WITH (UPDLOCK) {where}";
            var current = (int)(await command.ExecuteScalarAsync(token))!;
            var apply = EventOrder.Check(current, context.Message.Version);
            var change = apply ? "applied=applied+1, effects=effects+1" : "stale=stale+1";
            command.CommandText = $"UPDATE {fixture._table} SET {change} {where}";
            (await command.ExecuteNonQueryAsync(token)).ShouldBe(1);
        }
    }

    private static void Add(DbCommand command, string name, int value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private async Task<(int Applied, int Effects, int Stale)> ReadAsync(int projection, int stream)
    {
        await using var connection = _connect();
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT applied, effects, stale FROM {_table} WHERE projection_id=@projection AND stream_id=@stream";
        Add(command, "@projection", projection);
        Add(command, "@stream", stream);
        await using var reader = await command.ExecuteReaderAsync(Token);
        (await reader.ReadAsync(Token)).ShouldBeTrue();
        return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    private async Task ExecuteAsync(string sql, CancellationToken token)
    {
        await using var connection = _connect();
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(token);
    }

    public async ValueTask DisposeAsync()
    {
        _timeout.Dispose();
        if (_first is not null) await _first.DisposeAsync();
        if (_replica is not null) await _replica.DisposeAsync();
        if (_created) await ExecuteAsync($"DROP TABLE {_table}", default);
    }
}
