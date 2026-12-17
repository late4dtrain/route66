using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using RabbitMQ.Client;
using Shouldly;

namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

internal sealed class RabbitMqProducerFixture : IAsyncDisposable
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private readonly string _settings = Environment.GetEnvironmentVariable(RabbitMqBrokerTheoryAttribute.ConnectionStringVariable)!;
    private readonly string _exchange = $"route66-tests-{Guid.NewGuid():N}";
    private readonly string _queue = $"route66-tests-{Guid.NewGuid():N}";
    private readonly Clock _clock = new();
    private readonly InMemoryOutboxStore _store;
    private IConnection? _connection;
    private IChannel? _channel;
    private string _audit = null!;
    private string _messageId = null!;

    public RabbitMqProducerFixture() => _store = new InMemoryOutboxStore(_clock);

    public async Task GivenAnExchangeWithAnAuditQueueAndAConsumerQueue()
    {
        _connection = await new ConnectionFactory { Uri = new Uri(_settings) }.CreateConnectionAsync();
        _channel = await _connection.CreateChannelAsync();
        await _channel.ExchangeDeclareAsync(_exchange, ExchangeType.Fanout, durable: true, autoDelete: true);
        _audit = (await _channel.QueueDeclareAsync(string.Empty, durable: false, exclusive: true, autoDelete: true)).QueueName;
        await _channel.QueueBindAsync(_audit, _exchange, string.Empty);
        await _channel.QueueDeclareAsync(_queue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-expires"] = 60_000 });
        await _channel.QueueBindAsync(_queue, _exchange, string.Empty);
    }

    public async Task WhenTheProducerStopsAfterConfirmationBeforeCheckpoint(Guid orderId)
    {
        var interrupted = new InterruptedStore(_store);
        await using var first = Publisher(interrupted);
        var result = await first.GetRequiredService<IProducerOutbox>().ExecuteAsync("place", orderId.ToString("N"),
            (writer, token) => writer.PublishAsync(new Placed(orderId), token));
        result.Status.ShouldBe(ProducerStatus.Committed);
        _messageId = result.MessageIds.ShouldHaveSingleItem();
        interrupted.CheckpointAttempts.ShouldBe(1);
        (await _channel!.MessageCountAsync(_audit)).ShouldBe(1u);
    }

    public async Task WhenAnotherReplicaReclaimsTheExpiredLease()
    {
        await using var second = Publisher(_store);
        var dispatcher = second.GetRequiredService<OutboxDispatcher>();
        (await dispatcher.DrainAsync()).ShouldBe(0);
        _clock.Advance(Lease);
        (await dispatcher.DrainAsync()).ShouldBe(1);
        _clock.Advance(Lease);
        (await dispatcher.DrainAsync()).ShouldBe(0);
    }

    private ServiceProvider Publisher(IProducerOutboxStore store)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:orders");
            routes.UseRabbitMq(_settings, broker => broker.Publish<Placed>().RequireRoute().To(_exchange));
            routes.UseOutbox(options =>
            {
                options.ProducerOnly = true;
                options.LeaseDuration = Lease;
                options.UseStore(store);
            });
        });
        return services.BuildServiceProvider(validateScopes: true);
    }

    public async Task ThenBothBrokerCopiesCarryTheCommittedMessageId()
    {
        for (var copy = 0; copy < 2; copy++)
        {
            var item = (await _channel!.BasicGetAsync(_audit, autoAck: true)).ShouldNotBeNull();
            item.BasicProperties.MessageId.ShouldBe(_messageId);
            RabbitMqMessageReader.TryRead(item.BasicProperties, item.Body, out _).ShouldNotBeNull().Id.ShouldBe(_messageId);
        }
        (await _channel!.BasicGetAsync(_audit, autoAck: true)).ShouldBeNull();
    }

    public async Task AndTheConsumerAcknowledgesBothCopiesButProcessesTheOrderOnce(Guid orderId)
    {
        var projection = new Projection();
        var services = new ServiceCollection();
        services.AddSingleton<IEventHandler<Placed>>(projection);
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:shipping");
            routes.UseRabbitMq(_settings, broker => broker.Receive<Placed>().RequireHandler().From(_queue));
            routes.UseOutbox(options => options.UseInMemoryStore());
        });
        await using var consumer = services.BuildServiceProvider(validateScopes: true);
        var receiver = consumer.GetRequiredService<RabbitMqReceiveLoop>();
        using var settlements = new MetricCollector<long>(consumer.GetRequiredService<Route66Metrics>().Meter, "route66.settlements");
        await receiver.StartAsync();
        await settlements.WaitForMeasurementsAsync(2, TimeSpan.FromSeconds(15));
        await receiver.StopAsync();
        var calls = settlements.GetMeasurementSnapshot();
        calls.Count.ShouldBe(2);
        foreach (var call in calls)
        {
            call.Tags.ShouldContainKeyAndValue("route66.settlement.operation", "ack");
            call.Tags.ShouldContainKeyAndValue("route66.settlement.outcome", "succeeded");
        }
        projection.Orders.ShouldHaveSingleItem().ShouldBe(orderId);
        (await _channel!.BasicGetAsync(_queue, autoAck: true)).ShouldBeNull();
    }

    public async ValueTask DisposeAsync()
    {
        await using var connection = _connection;
        await using var channel = _channel;
        if (channel?.IsOpen == true)
        {
            await channel.QueueDeleteAsync(_queue, ifUnused: false, ifEmpty: false);
            await channel.ExchangeDeleteAsync(_exchange);
        }
    }

    private sealed record Placed(Guid OrderId) : IEvent;

    private sealed class Projection : IEventHandler<Placed>
    {
        public List<Guid> Orders { get; } = new();

        public Task HandleAsync(IMessageContext<Placed> context, CancellationToken cancellationToken)
        {
            Orders.Add(context.Message.OrderId);
            return Task.CompletedTask;
        }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan amount) => _now += amount;
    }

    // The send has returned with publisher confirmation when the dispatcher asks to advance.
    // Lose that first checkpoint, leaving the original claim intact for a restarted worker.
    private sealed class InterruptedStore(InMemoryOutboxStore store) : IProducerOutboxStore
    {
        public int CheckpointAttempts { get; private set; }

        public Task<bool> AdvanceAsync(OutboxBatch batch, int nextIndex, bool completed, CancellationToken token) =>
            ++CheckpointAttempts == 1 ? Task.FromResult(false) : store.AdvanceAsync(batch, nextIndex, completed, token);
        public Task InitializeAsync(CancellationToken token) => store.InitializeAsync(token);
        public Task<IOutboxTransaction?> BeginAsync(string owner, string id, CancellationToken token) =>
            store.BeginAsync(owner, id, token);
        public Task<string?> FindOperationAsync(string owner, string id, CancellationToken token) =>
            store.FindOperationAsync(owner, id, token);
        public Task<bool> CancelAsync(string owner, string id, CancellationToken token) =>
            store.CancelAsync(owner, id, token);
        public Task<OutboxBatch?> ClaimAsync(string owner, string? id, TimeSpan leaseDuration, CancellationToken token) =>
            store.ClaimAsync(owner, id, leaseDuration, token);
        public Task DeferAsync(OutboxBatch batch, TimeSpan delay, CancellationToken token) =>
            store.DeferAsync(batch, delay, token);
        public Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token) =>
            store.PurgeAsync(owner, retention, maxCount, token);
    }
}
