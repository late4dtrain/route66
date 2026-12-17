using System.Text.Json;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Batching;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Outbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Shouldly;

namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

internal sealed class RabbitMqRequiredRouteFixture : IAsyncDisposable
{
    private readonly string _exchange = $"route66-tests-{Guid.NewGuid():N}";
    private readonly List<string> _queues = new();
    private readonly Clock _clock = new();
    private string? _alternate;
    private IConnection? _connection;
    private IChannel? _channel;
    private ServiceProvider? _app;
    private Exception? _error;
    private BatchItem<Completed>[] _items = null!;
    private IReadOnlyList<BatchOutcome> _unrouted = null!;
    private IReadOnlyList<BatchOutcome> _retried = null!;

    public Task GivenAPooledExchange() => CreateExchangeAsync(false, false, 1);
    public Task GivenAnExchange(bool configured, bool alternate) => CreateExchangeAsync(configured, alternate, 0);

    private async Task CreateExchangeAsync(bool configured, bool alternate, int poolSize)
    {
        var settings = Environment.GetEnvironmentVariable(RabbitMqBrokerTheoryAttribute.ConnectionStringVariable)!;
        _connection = await new ConnectionFactory { Uri = new Uri(settings) }.CreateConnectionAsync();
        _channel = await _connection.CreateChannelAsync();
        Dictionary<string, object?>? arguments = null;
        if (alternate)
        {
            _alternate = _exchange + "-alternate";
            await _channel.ExchangeDeclareAsync(_alternate, ExchangeType.Fanout, durable: false, autoDelete: false);
            arguments = new() { ["alternate-exchange"] = _alternate };
        }
        await _channel.ExchangeDeclareAsync(_exchange, ExchangeType.Direct, durable: false, autoDelete: false, arguments: arguments);

        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.UseDirect(direct => direct.Receive<Complete>().WithHandler<Handler>());
            routes.UseOutbox(options => options.UseStore(new InMemoryOutboxStore(_clock)));
            if (configured)
            {
                routes.AddMessageTypesFrom(typeof(Completed).Assembly);
                routes.UseRabbitMq(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionString"] = settings,
                    ["Publish:0:MessageType"] = typeof(Completed).FullName,
                    ["Publish:0:Exchange"] = _exchange,
                    ["Publish:0:RoutingKey"] = "complete",
                    ["Publish:0:RequireRoute"] = "true"
                }).Build());
            }
            else
            {
                routes.UseRabbitMq(settings, broker =>
                {
                    broker.PublisherPool.Size = poolSize;
                    broker.Publish<Completed>().RequireRoute().To(_exchange, "complete");
                });
            }
        });
        _app = services.BuildServiceProvider(validateScopes: true);
    }

    public async Task GivenBoundQueues(int count)
    {
        for (var i = 0; i < count; ++i)
        {
            var queue = await _channel!.QueueDeclareAsync(string.Empty, durable: false, exclusive: true, autoDelete: true);
            _queues.Add(queue.QueueName);
            await _channel.QueueBindAsync(queue.QueueName, _alternate ?? _exchange, "complete");
        }
    }

    public async Task WhenSendingAnUnroutableBatchAndRestoringItsBinding(Guid id)
    {
        var router = _app!.GetRequiredService<IBatchRouter>();
        _items = [new(new Completed(id)), new(new Completed(Guid.NewGuid()))];
        _unrouted = await router.PublishBatchAsync(_items);
        await GivenBoundQueues(1);
        _retried = await router.PublishBatchAsync(_items);
        await _app!.GetRequiredService<IEventRouter>().PublishAsync(new Completed(id));
    }

    public void ThenTheBatchStoppedAtTheReturn()
    {
        _unrouted[0].Status.ShouldBe(BatchStatus.Failed);
        _unrouted[0].Error.ShouldBeOfType<PublishReturnException>();
        _unrouted[1].Status.ShouldBe(BatchStatus.Unattempted);
    }

    public async Task ThenTheBrokerConfirmedTheRetriedBatchInOrder()
    {
        var queue = _queues.Single();
        for (var i = 0; i < _items.Length; i++)
        {
            _retried[i].Status.ShouldBe(BatchStatus.Confirmed);
            var item = (await _channel!.BasicGetAsync(queue, autoAck: true)).ShouldNotBeNull();
            item.BasicProperties.MessageId.ShouldBe(_items[i].Metadata.MessageId);
            JsonSerializer.Deserialize<Completed>(item.Body.Span).ShouldBe(_items[i].Message);
        }
        (await _channel!.BasicGetAsync(queue, autoAck: true)).ShouldNotBeNull();
        (await _channel.BasicGetAsync(queue, autoAck: true)).ShouldBeNull();
    }

    public async Task WhenPublishing(Guid id, bool scheduled)
    {
        var router = _app!.GetRequiredService<IEventRouter>();
        _error = await Record.ExceptionAsync(() => scheduled
            ? router.SchedulePublishAsync(new Completed(id), TimeSpan.FromSeconds(2))
            : router.PublishAsync(new Completed(id)));
    }

    public void ThenTheBrokerReturnedTheEvent() => _error.ShouldBeOfType<PublishReturnException>().IsReturn.ShouldBeTrue();

    public Task WhenAHandlerCommitsAnUnroutableEvent(Guid id) =>
        _app!.GetRequiredService<ICommandRouter>().SendAsync(new Complete(id));

    public async Task WhenTheBindingIsRestoredAndTheOutboxDrained()
    {
        var dispatcher = _app!.GetRequiredService<OutboxDispatcher>();
        (await dispatcher.DrainAsync()).ShouldBe(0);
        await GivenBoundQueues(1);
        _clock.Advance();
        (await dispatcher.DrainAsync()).ShouldBe(1);
        _clock.Advance();
        (await dispatcher.DrainAsync()).ShouldBe(0);
    }

    public async Task ThenEveryQueueReceivedOneCopy(Guid id)
    {
        _error.ShouldBeNull();
        _queues.ShouldNotBeEmpty();
        foreach (var queue in _queues)
        {
            var item = (await _channel!.BasicGetAsync(queue, autoAck: true)).ShouldNotBeNull();
            JsonSerializer.Deserialize<Completed>(item.Body.Span).ShouldBe(new Completed(id));
            (await _channel.BasicGetAsync(queue, autoAck: true)).ShouldBeNull();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await using var connection = _connection;
        await using var channel = _channel;
        await using var app = _app;
        if (channel?.IsOpen == true)
        {
            await channel.ExchangeDeleteAsync(_exchange);
            if (_alternate is not null)
            {
                await channel.ExchangeDeleteAsync(_alternate);
            }
        }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance() => _now += TimeSpan.FromMinutes(1);
    }

    public sealed record Complete(Guid Id) : ICommand;
    public sealed record Completed(Guid Id) : IEvent;

    public sealed class Handler : ICommandHandler<Complete>
    {
        public Task HandleAsync(IMessageContext<Complete> context, CancellationToken cancellationToken) =>
            context.PublishAsync(new Completed(context.Message.Id), cancellationToken);
    }
}
