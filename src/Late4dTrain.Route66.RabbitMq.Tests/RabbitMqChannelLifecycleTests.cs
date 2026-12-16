using System.Reflection;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqChannelLifecycleTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly ReceivedMessageProcessor _messages;
    private readonly Recorder _recorder = new();

    public RabbitMqChannelLifecycleTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IEventHandler<Notice>>(_recorder);
        services.AddRoute66(_ => { });
        _provider = services.BuildServiceProvider();
        _messages = new ReceivedMessageProcessor(new Dictionary<string, Type> { ["notice"] = typeof(Notice) },
            new SystemTextJsonMessageSerializer(), _provider.GetRequiredService<HandlerRunner>());
    }

    public void Dispose() => _provider.Dispose();

    [Fact]
    public void ZeroConcurrencyIsRejectedInCode()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddRoute66(routes =>
            routes.UseRabbitMq("unused", broker =>
            {
                broker.MaxConcurrentMessages = 0;
                broker.Receive<Notice>().From("notices");
            })));

        Assert.Contains(nameof(Route66RabbitMqOptions.MaxConcurrentMessages), error.Message);
    }

    [Fact]
    public void ZeroConcurrencyIsRejectedInConfiguration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RabbitMq:ConnectionString"] = "unused",
            ["RabbitMq:MaxConcurrentMessages"] = "0"
        }).Build();

        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddRoute66(configuration,
            routes => routes.UseRabbitMq(broker => broker.Receive<Notice>().From("notices"))));

        Assert.Contains(nameof(Route66RabbitMqOptions.MaxConcurrentMessages), error.Message);
    }

    [Fact]
    public void ZeroConcurrencyIsRejectedByTheLoop()
    {
        using var connection = Connect();
        Assert.Throws<ArgumentOutOfRangeException>("maxConcurrentMessages",
            () => new RabbitMqReceiveLoop(connection, "notices", 0, _messages, NullLogger.Instance));
    }

    [Fact]
    public async Task OneWorkerProcessesAndAcknowledgesADelivery()
    {
        var channel = new TestChannel();
        await using var connection = Connect(channel);
        await using var loop = new RabbitMqReceiveLoop(connection, "notices", 1, _messages, NullLogger.Instance);
        await loop.StartAsync();
        Assert.Equal((ushort)1, channel.Concurrency);
        Assert.Equal((ushort)1, channel.Prefetch);

        var properties = new BasicProperties
        {
            MessageId = "first",
            ContentType = "application/json",
            Headers = new Dictionary<string, object?> { ["cloudEvents_type"] = "notice" }
        };
        await channel.Consumer!.HandleBasicDeliverAsync("tag", 17, false, "", "notices", properties,
            "{}"u8.ToArray(), CancellationToken.None);

        Assert.Equal("first", _recorder.MessageId);
        Assert.Equal(17UL, channel.Acknowledged);
        await loop.StopAsync();
        Assert.Equal(1, channel.Disposals);
    }

    [Theory]
    [InlineData(nameof(IChannel.BasicQosAsync), false)]
    [InlineData(nameof(IChannel.BasicQosAsync), true)]
    [InlineData(nameof(IChannel.BasicConsumeAsync), false)]
    [InlineData(nameof(IChannel.BasicConsumeAsync), true)]
    public async Task FailedReceiverSetupDisposesItsChannelAndAllowsRestart(string operation, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var failed = new TestChannel(operation, cancel ? cancellation : null);
        var retry = new TestChannel();
        await using var connection = Connect(failed, retry);
        await using var loop = new RabbitMqReceiveLoop(connection, "notices", 1, _messages, NullLogger.Instance);

        await AssertFailureAsync(cancel, () => loop.StartAsync(cancellation.Token));
        Assert.Equal(1, failed.Disposals);
        await loop.StartAsync();
        Assert.NotNull(retry.Consumer);
        await loop.StopAsync();
        Assert.Equal(1, retry.Disposals);
    }

    [Theory]
    [InlineData(nameof(IChannel.BasicCancelAsync), false)]
    [InlineData(nameof(IChannel.BasicCancelAsync), true)]
    [InlineData(nameof(IChannel.CloseAsync), false)]
    [InlineData(nameof(IChannel.CloseAsync), true)]
    public async Task FailedStopStillDisposesTheChannelExactlyOnce(string operation, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var channel = new TestChannel(operation, cancel ? cancellation : null);
        await using var connection = Connect(channel);
        await using var loop = new RabbitMqReceiveLoop(connection, "notices", 1, _messages, NullLogger.Instance);
        await loop.StartAsync();

        await AssertFailureAsync(cancel, () => loop.StopAsync(cancellation.Token));
        Assert.Equal(1, channel.Disposals);
        await loop.StopAsync();
        Assert.Equal(1, channel.Disposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedReplyConsumerSetupDisposesItsChannelAndTheNextQueryUsesANewOne(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var failed = new TestChannel(nameof(IChannel.BasicConsumeAsync), cancel ? cancellation : null);
        var retry = new TestChannel();
        await using var connection = Connect(failed, retry);
        await using (var queries = new RabbitMqQueryChannel(connection, new PendingQueries()))
        {
            await AssertFailureAsync(cancel, () => queries.PublishAsync("orders", new BasicProperties(), default, cancellation.Token));
            Assert.Equal(1, failed.Disposals);
            await queries.PublishAsync("orders", new BasicProperties(), default);
            Assert.Equal(1, retry.Publishes);
        }
        Assert.Equal(1, retry.Disposals);
    }

    private static async Task AssertFailureAsync(bool cancel, Func<Task> action)
    {
        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(action);
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(action);
        }
    }

    public sealed record Notice : IEvent;

    private sealed class Recorder : IEventHandler<Notice>
    {
        public string? MessageId { get; private set; }

        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken cancellationToken)
        {
            MessageId = context.MessageId;
            return Task.CompletedTask;
        }
    }

    private static RabbitMqConnection Connect(params TestChannel[] channels)
    {
        var available = new Queue<TestChannel>(channels);
        var connection = Proxy.For<IConnection>((method, args) => method switch
        {
            nameof(IConnection.CreateChannelAsync) => Task.FromResult(available.Dequeue().Open((CreateChannelOptions)args[0]!)),
            nameof(IConnection.CloseAsync) => Task.CompletedTask,
            nameof(IAsyncDisposable.DisposeAsync) => ValueTask.CompletedTask,
            _ => throw new InvalidOperationException($"Unexpected connection call to {method}.")
        });
        var factory = Proxy.For<IConnectionFactory>((method, _) => method == nameof(IConnectionFactory.CreateConnectionAsync)
            ? Task.FromResult(connection)
            : throw new InvalidOperationException($"Unexpected factory call to {method}."));
        return new RabbitMqConnection(factory);
    }

    private sealed class TestChannel(string? failureAt = null, CancellationTokenSource? cancellation = null)
    {
        public ushort? Concurrency { get; private set; }
        public ushort Prefetch { get; private set; }
        public IAsyncBasicConsumer? Consumer { get; private set; }
        public ulong Acknowledged { get; private set; }
        public int Disposals { get; private set; }
        public int Publishes { get; private set; }

        public IChannel Open(CreateChannelOptions options)
        {
            Concurrency = options.ConsumerDispatchConcurrency;
            return Proxy.For<IChannel>(Call);
        }

        private object Call(string method, object?[] args)
        {
            if (method == failureAt)
            {
                cancellation?.Cancel();
                ((CancellationToken)args[^1]!).ThrowIfCancellationRequested();
                throw new IOException(method);
            }

            switch (method)
            {
                case "get_IsOpen":
                    return Disposals == 0;
                case nameof(IChannel.BasicQosAsync):
                    Prefetch = (ushort)args[1]!;
                    return Task.CompletedTask;
                case nameof(IChannel.BasicConsumeAsync):
                    Consumer = args.OfType<IAsyncBasicConsumer>().Single();
                    return Task.FromResult("tag");
                case nameof(IChannel.BasicAckAsync):
                    Acknowledged = (ulong)args[0]!;
                    return ValueTask.CompletedTask;
                case nameof(IChannel.BasicPublishAsync):
                    Publishes++;
                    return ValueTask.CompletedTask;
                case nameof(IChannel.BasicCancelAsync):
                case nameof(IChannel.CloseAsync):
                    return Task.CompletedTask;
                case nameof(IAsyncDisposable.DisposeAsync):
                    Disposals++;
                    return ValueTask.CompletedTask;
                default:
                    throw new InvalidOperationException($"Unexpected channel call to {method}.");
            }
        }
    }

    public class Proxy : DispatchProxy
    {
        private Func<string, object?[], object?> _call = null!;

        public static T For<T>(Func<string, object?[], object?> call) where T : class
        {
            var proxy = Create<T, Proxy>();
            ((Proxy)(object)proxy)._call = call;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => _call(method!.Name, args!);
    }
}
