using System.Security.Claims;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Operations;
using Late4dTrain.Route66.Operations.Recovery;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recovery;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

[Trait("Category", "Integration")]
public class RabbitMqRecoveryBrokerTests
{
    [RabbitMqBrokerTheory]
    [AutoData]
    public async Task TransientEventIsAcknowledgedThenRetriedByAFreshWorkerWithoutRepublishing(Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenAnUnavailableProjectionAndAnAuditBinding())
            .When(_ => fixture.WhenTheEventIsPublishedAndTheReceiverStopsAfterHandoff())
            .Then(_ => fixture.ThenTheOriginalDeliveryIsAcknowledged())
            .And(_ => fixture.AndAFreshWorkerRetriesOnlyTheProjectionWhenDue())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task DeadLettersAreImportedOnlyAfterDurableHandoff(bool provision, Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenAnEventInTheDeadLetterQueue(provision))
            .When(_ => fixture.WhenTheStoreReplyIsLostBeforeAcknowledgement())
            .Then(_ => fixture.ThenReimportingTheSameDeliveryKeepsOneQuarantine())
            .And(_ => fixture.AndOnlyAnExplicitResumeRunsTheOriginalConsumer())
            .BDDfy();
    }

    private sealed record Placed(Guid OrderId) : IEvent;

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Scenario(Guid id) : IAsyncDisposable, IEventHandler<Placed>
    {
        private const string Endpoint = "orders.projection";
        private readonly string _settings = Environment.GetEnvironmentVariable(RabbitMqBrokerTheoryAttribute.ConnectionStringVariable)!;
        private readonly string _source = $"route66-orders-{id:N}";
        private readonly string _exchange = $"route66-exchange-{id:N}";
        private readonly string _audit = $"route66-audit-{id:N}";
        private readonly InMemoryRecoveryStore _store = new();
        private readonly Clock _clock = new();
        private bool _unavailable;
        private readonly List<string> _delivered = new();
        private ServiceProvider _services = null!;
        private string _messageId = null!;
        private RecoverySummary _record = null!;
        private RecoveryDispatcher Dispatcher => _services.GetRequiredService<RecoveryDispatcher>();
        private readonly ClaimsPrincipal _operator = new(new ClaimsIdentity("incident"));
        private Route66Management _management = null!;
        private readonly string _deadLetters = $"route66-dlq-{id:N}";
        private IConnection? _connection;
        private IChannel? _channel;

        private async Task DeclareQueuesAsync(bool provision = false)
        {
            var factory = new ConnectionFactory { Uri = new Uri(_settings) };
            _connection = await factory.CreateConnectionAsync();
            _channel = await _connection.CreateChannelAsync();
            if (provision)
            {
                await _services.EnsureRabbitMqEntitiesCreatedAsync();
                return;
            }
            await _channel.QueueDeclareAsync(_deadLetters, durable: true, exclusive: false, autoDelete: false,
                arguments: new Dictionary<string, object?> { ["x-expires"] = 60_000 });
            await _channel.QueueDeclareAsync(_source, durable: true, exclusive: false, autoDelete: false,
                arguments: new Dictionary<string, object?>
                {
                    ["x-expires"] = 60_000,
                    ["x-dead-letter-exchange"] = string.Empty,
                    ["x-dead-letter-routing-key"] = _deadLetters
                });
        }

        public async Task GivenAnUnavailableProjectionAndAnAuditBinding()
        {
            await DeclareQueuesAsync();
            await _channel!.ExchangeDeclareAsync(_exchange, ExchangeType.Fanout, durable: false, autoDelete: true);
            await _channel.QueueDeclareAsync(_audit, durable: false, exclusive: true, autoDelete: true);
            await _channel.QueueBindAsync(_audit, _exchange, string.Empty);
            await _channel.QueueBindAsync(_source, _exchange, string.Empty);
            _unavailable = true;
            _services = Build();
        }

        public async Task WhenTheEventIsPublishedAndTheReceiverStopsAfterHandoff()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var receiver = _services.GetRequiredService<RabbitMqReceiveLoop>();
            await receiver.StartAsync(timeout.Token);
            var message = await EnvelopeAsync();
            await _channel!.BasicPublishAsync(_exchange, string.Empty, false, RabbitMqMessageFactory.CreateProperties(message), message.Data);
            while ((await Dispatcher.ListAsync(token: timeout.Token)).Count == 0)
            {
                await Task.Delay(20, timeout.Token);
            }
            await receiver.StopAsync(timeout.Token);
            await _services.DisposeAsync();
        }

        public async Task ThenTheOriginalDeliveryIsAcknowledged()
        {
            // Closing the consuming channel first returns any unacknowledged delivery to the queue.
            (await _channel!.BasicGetAsync(_source, autoAck: true)).ShouldBeNull();
            (await _channel.BasicGetAsync(_deadLetters, autoAck: true)).ShouldBeNull();
            (await _channel.BasicGetAsync(_audit, autoAck: true)).ShouldNotBeNull().BasicProperties.MessageId.ShouldBe(_messageId);
            _delivered.ShouldHaveSingleItem().ShouldBe(_messageId);
        }

        public async Task AndAFreshWorkerRetriesOnlyTheProjectionWhenDue()
        {
            _unavailable = false;
            _services = Build();
            var pending = (await Dispatcher.ListAsync()).ShouldHaveSingleItem();
            pending.Status.ShouldBe(RecoveryStatus.Pending);
            pending.AvailableAt!.Value.ShouldBeGreaterThan(_clock.Now);
            (await Dispatcher.DrainAsync()).ShouldBe(0);
            _clock.Now = pending.AvailableAt.Value;
            (await Dispatcher.DrainAsync()).ShouldBe(1);
            (await Dispatcher.DrainAsync()).ShouldBe(0);
            (await Dispatcher.ListAsync()).ShouldHaveSingleItem().Status.ShouldBe(RecoveryStatus.Completed);
            _delivered.ShouldBe(new[] { _messageId, _messageId });
            (await _channel!.BasicGetAsync(_audit, autoAck: true)).ShouldBeNull();
            (await _channel.BasicGetAsync(_source, autoAck: true)).ShouldBeNull();
        }

        public async Task GivenAnEventInTheDeadLetterQueue(bool provision)
        {
            _services = Build(provision);
            await DeclareQueuesAsync(provision);
            var message = await EnvelopeAsync();
            await _channel!.BasicPublishAsync(string.Empty, _source, false, RabbitMqMessageFactory.CreateProperties(message), message.Data);
            await WaitForMessageAsync(_source);
            var delivery = (await _channel.BasicGetAsync(_source, autoAck: false)).ShouldNotBeNull();
            await _channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false);
            await WaitForMessageAsync(_deadLetters);
        }

        private async Task WaitForMessageAsync(string queue)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (await _channel!.MessageCountAsync(queue, timeout.Token) == 0)
            {
                await Task.Delay(20, timeout.Token);
            }
        }

        public async Task WhenTheStoreReplyIsLostBeforeAcknowledgement()
        {
            await using var connection = new RabbitMqConnection(new ConnectionFactory { Uri = new Uri(_settings) });
            var interrupted = new RabbitMqDeadLetterImporter(connection, _source, _deadLetters,
                _services.GetRequiredService<BrokerEndpoint>(), new LostResponse(Dispatcher));
            await Assert.ThrowsAsync<IOException>(() => interrupted.ImportAsync(1));
            await WaitForMessageAsync(_deadLetters);
        }

        public async ValueTask DisposeAsync()
        {
            await using var provider = _services;
            await using var connection = _connection;
            await using var channel = _channel;
            if (channel?.IsOpen == true)
            {
                await channel.QueueDeleteAsync(_source);
                await channel.QueueDeleteAsync(_deadLetters);
            }
        }

        private ServiceProvider Build(bool provision = false)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IEventHandler<Placed>>(this);
            services.AddSingleton<TimeProvider>(_clock);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:orders:reader");
                routes.UseRecovery(options => options.UseInMemoryStoreForTests(_store));
                var registration = routes.UseRabbitMq(_settings, mq =>
                {
                    if (!provision)
                    {
                        mq.Publish<Placed>().To(_exchange);
                    }
                    mq.Receive<Placed>().DurableRetry(Endpoint, deadLetterQueue: _deadLetters).From(_source);
                });
                if (provision)
                {
                    registration.EnsureCreated();
                }
            });
            return services.BuildServiceProvider(validateScopes: true);
        }

        private async Task<MessageEnvelope> EnvelopeAsync()
        {
            var envelope = await new MessageEnvelopeFactory(new Uri("urn:orders:publisher"))
                .CreateAsync(new Placed(id), new SystemTextJsonMessageSerializer());
            _messageId = envelope.Id;
            return envelope;
        }

        public async Task ThenReimportingTheSameDeliveryKeepsOneQuarantine()
        {
            _record = (await Dispatcher.ListAsync()).ShouldHaveSingleItem();
            _record.EndpointId.ShouldBe(Endpoint);
            _record.Status.ShouldBe(RecoveryStatus.Quarantined);
            _record.CanResume.ShouldBeTrue();
            var importer = _services.GetServices<RabbitMqDeadLetterImporter>().Single(x => x.EndpointId == Endpoint);
            _services.GetServices<IDeadLetterImporter>().Single().ShouldBeSameAs(importer);
            var target = new RecoveryManagementEndpoint("orders", Endpoint, Dispatcher, importSource: "native", importer: importer);
            _management = new Route66Management([target], (_, _, _, _, _) => ValueTask.FromResult<string?>("on-call"),
                allowResume: true, allowImport: true);
            (await _management.ImportAsync(_operator, "orders", Endpoint, "native", 1)).ShouldBe(1);
            (await _management.ImportAsync(_operator, "orders", Endpoint, "native", 1)).ShouldBe(0);
            (await Dispatcher.ListAsync()).ShouldHaveSingleItem().Revision.ShouldBe(_record.Revision);
            (await Dispatcher.DrainAsync()).ShouldBe(0);
            _delivered.ShouldBeEmpty();
        }

        public async Task AndOnlyAnExplicitResumeRunsTheOriginalConsumer()
        {
            var failed = (await _management.ListFailedAsync(_operator, "orders", Endpoint)).Items.ShouldHaveSingleItem();
            var preview = await _management.PreviewAsync(_operator, "orders", Endpoint, failed.RecordId);
            preview.CanResume.ShouldBeTrue();
            Task<AcceptedResume> Resume() => _management.ResumeAsync(_operator, "orders", Endpoint, preview.RecordId,
                preview.Revision, "repair", "Projection restored");
            var accepted = await Resume();
            (await Resume()).Revision.ShouldBe(accepted.Revision);
            _delivered.ShouldBeEmpty();
            (await Dispatcher.DrainAsync()).ShouldBe(1);
            (await Dispatcher.DrainAsync()).ShouldBe(0);
            _delivered.ShouldHaveSingleItem().ShouldBe(_messageId);
            var completed = await _management.PreviewAsync(_operator, "orders", Endpoint, preview.RecordId);
            completed.State.ShouldBe("Completed");
        }

        public Task HandleAsync(IMessageContext<Placed> context, CancellationToken cancellationToken)
        {
            context.Message.OrderId.ShouldBe(id);
            _delivered.Add(context.MessageId);
            if (_unavailable)
            {
                throw new IOException("Projection unavailable.");
            }
            return Task.CompletedTask;
        }
    }

    private sealed class LostResponse(IBrokerRecovery storage) : IBrokerRecovery
    {
        public Task<ReceiveResult> ProcessAsync(BrokerEndpoint endpoint, MessageEnvelope envelope, CancellationToken token) =>
            throw new InvalidOperationException("Import cannot invoke the live receiver.");

        public async Task ImportAsync(BrokerEndpoint endpoint, MessageEnvelope? envelope, string reference, ReadOnlyMemory<byte> body,
            CancellationToken token)
        {
            await storage.ImportAsync(endpoint, envelope, reference, body, token);
            throw new IOException("The store response was lost.");
        }
    }
}
