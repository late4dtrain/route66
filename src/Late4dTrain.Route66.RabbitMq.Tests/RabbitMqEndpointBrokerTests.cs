using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using Late4dTrain.Route66.Recovery;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

[Trait("Category", "Integration")]
public class RabbitMqEndpointBrokerTests
{
    [RabbitMqBrokerTheory]
    [AutoData]
    public async Task NamedSubscribersReceiveIndependentCopiesAcrossVersions(Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenTwoSubscribersWithDifferentBindings())
            .When(_ => fixture.WhenTheBoardReceivesAGapAndALatePredecessor())
            .Then(_ => fixture.ThenTheBoardRepairsItsSequenceWithoutRepublishing())
            .BDDfy();
    }

    [MessageType("ready.rabbit.v2")]
    public sealed record Ready(int Value) : IEvent;

    [MessageType("ready.rabbit.v1")]
    public sealed record Earlier(int Value) : IEvent;

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Subscriber(bool ordered, int count) : IEventHandler<Ready>
    {
        public readonly List<(int Value, MessageMetadata Metadata)> Seen = new();
        public readonly List<int> Applied = new();
        public readonly TaskCompletionSource Complete = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task HandleAsync(IMessageContext<Ready> context, CancellationToken token)
        {
            var metadata = ((IMessageMetadataContext)context).Metadata;
            Seen.Add((context.Message.Value, metadata));
            if (!ordered || EventOrder.Check(Applied.Count, metadata.Event.Sequence!.Value))
                Applied.Add(context.Message.Value);
            if (Seen.Count >= count) Complete.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class Scenario(Guid id) : IAsyncDisposable
    {
        private readonly string _settings = Environment.GetEnvironmentVariable(RabbitMqBrokerTheoryAttribute.ConnectionStringVariable)!;
        private readonly string _exchange = $"route66-stream-{id:N}";
        private readonly string _first = $"route66-board-{id:N}";
        private readonly string _second = $"route66-mail-{id:N}";
        private readonly Subscriber _board = new(true, 4);
        private readonly Subscriber _mail = new(false, 3);
        private readonly Clock _clock = new();
        private readonly DateTimeOffset _occurred = DateTimeOffset.UnixEpoch.AddDays(19000);
        private ServiceProvider _provider = null!;
        private RabbitMqReceiveLoop[] _loops = Array.Empty<RabbitMqReceiveLoop>();
        private IConnection? _connection;
        private IChannel? _channel;

        public async Task GivenTwoSubscribersWithDifferentBindings()
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(_clock);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:consumer");
                routes.EventContract<Ready>("board", c => c.Alias("ready.rabbit.v1"));
                routes.UseRecovery(options =>
                {
                    options.UseInMemoryStoreForTests();
                    options.Policy.InitialDelay = TimeSpan.FromSeconds(1);
                    options.Policy.JitterRatio = 0;
                });
                routes.UseRabbitMq(_settings, mq =>
                {
                    mq.Receive<Ready>().Endpoint("board").WithHandler(_ => _board).RequireHandler()
                        .DurableRetry("board").From(_first).BoundTo(_exchange, "v1").BoundTo(_exchange, "v2");
                    mq.Receive<Ready>().Endpoint("mail").WithHandler(_ => _mail).RequireHandler()
                        .From(_second).BoundTo(_exchange, "v2");
                }).EnsureCreated();
            });
            _provider = services.BuildServiceProvider(validateScopes: true);
            _connection = await new ConnectionFactory { Uri = new Uri(_settings) }.CreateConnectionAsync();
            _channel = await _connection.CreateChannelAsync();
            await _provider.EnsureRabbitMqEntitiesCreatedAsync();
            _loops = _provider.GetServices<RabbitMqReceiveLoop>().ToArray();
            foreach (var loop in _loops) await loop.StartAsync();
        }

        public async Task WhenTheBoardReceivesAGapAndALatePredecessor()
        {
            var factory = new MessageEnvelopeFactory(new Uri("urn:orders"));
            var serializer = new SystemTextJsonMessageSerializer();
            foreach (var value in new[] { 1, 3, 2, 2 })
            {
                using var metadata = MessageScope.BeginEvent(new EventMetadata(_occurred, "dinner", streamKey: "order-42", sequence: value));
                var envelope = value == 1 ? await factory.CreateAsync(new Earlier(value), serializer)
                    : await factory.CreateAsync(new Ready(value), serializer);
                await _channel!.BasicPublishAsync(_exchange, value == 1 ? "v1" : "v2", true,
                    RabbitMqMessageFactory.CreateProperties(envelope), envelope.Data);
            }
            await Task.WhenAll(_board.Complete.Task, _mail.Complete.Task).WaitAsync(TimeSpan.FromSeconds(30));
            foreach (var loop in _loops) await loop.StopAsync();
        }

        public async Task ThenTheBoardRepairsItsSequenceWithoutRepublishing()
        {
            var worker = _provider.GetRequiredService<RecoveryDispatcher>();
            var pending = (await worker.ListAsync()).ShouldHaveSingleItem();
            pending.EndpointId.ShouldBe("board");
            pending.ErrorCode.ShouldBe("sequence_gap");
            _board.Applied.ShouldBe(new[] { 1, 2 });
            _clock.Now = _clock.Now.AddSeconds(1);
            (await worker.DrainAsync()).ShouldBe(1);
            _board.Applied.ShouldBe(new[] { 1, 2, 3 });
            _board.Seen.First().Metadata.WireType.ShouldBe("ready.rabbit.v1");
            _board.Seen.Last().Metadata.MessageId.ShouldBe(_board.Seen[1].Metadata.MessageId);
            _board.Seen.All(x => x.Metadata.Endpoint == "board" && x.Metadata.Event.OccurredAt == _occurred).ShouldBeTrue();
            _mail.Applied.ShouldBe(new[] { 3, 2, 2 });
            _mail.Seen.All(x => x.Metadata.Endpoint == "mail").ShouldBeTrue();
            (await _channel!.BasicGetAsync(_second, autoAck: true)).ShouldBeNull();
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = _connection;
            await using var channel = _channel;
            if (_provider is not null) await _provider.DisposeAsync();
            if (channel?.IsOpen == true)
            {
                foreach (var queue in new[] { _first, _second })
                {
                    await channel.QueueDeleteAsync(queue);
                    await channel.QueueDeleteAsync(RabbitMqEntityCreator.GetDeadLetterQueueName(queue));
                }
                await channel.ExchangeDeleteAsync(_exchange);
            }
        }
    }
}
