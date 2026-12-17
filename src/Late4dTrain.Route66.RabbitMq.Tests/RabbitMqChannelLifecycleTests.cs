using System.Reflection;
using AutoFixture.Xunit2;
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
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqChannelLifecycleTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly ReceivedMessageProcessor _messages;
    private readonly Recorder _recorder = new();
    private string _noticeQueue = null!;
    private ushort _workers;
    private Exception? _error;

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

    [Theory]
    [InlineAutoData((ushort)0)]
    public void ZeroConcurrencyIsRejectedInCode(ushort workers, string queue)
    {
        this.Given(_ => GivenANoticeQueueWithWorkers(queue, workers))
            .When(_ => WhenRegisteringTheReceiverInCode())
            .Then(_ => ThenTheErrorShouldNameTheConcurrencySetting())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData((ushort)0)]
    public void ZeroConcurrencyIsRejectedInConfiguration(ushort workers, string queue)
    {
        this.Given(_ => GivenANoticeQueueWithWorkers(queue, workers))
            .When(_ => WhenRegisteringTheReceiverFromConfiguration())
            .Then(_ => ThenTheErrorShouldNameTheConcurrencySetting())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData((ushort)0)]
    public void ZeroConcurrencyIsRejectedByTheLoop(ushort workers, string queue)
    {
        this.Given(_ => GivenANoticeQueueWithWorkers(queue, workers))
            .When(_ => WhenConstructingTheReceiveLoop())
            .Then(_ => ThenTheLoopShouldRejectTheWorkerCount())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task OneWorkerProcessesAndAcknowledgesADelivery(string messageId, ulong deliveryTag)
    {
        var channel = new TestChannel();
        await using var connection = Connect(channel);
        await using var loop = new RabbitMqReceiveLoop(connection, "notices", 1, _messages, NullLogger.Instance);

        this.Given(_ => GivenASingleWorkerIsListening(loop))
            .When(_ => WhenANoticeArrives(channel, messageId, deliveryTag))
            .Then(_ => ThenTheChannelShouldUseOneWorkerAndOnePrefetch(channel))
            .And(_ => ThenTheNoticeShouldBeProcessedAndAcknowledged(channel, messageId, deliveryTag))
            .And(_ => ThenStoppingTheLoopShouldDisposeTheChannelOnce(loop, channel))
            .BDDfy();
    }

    private void GivenANoticeQueueWithWorkers(string queue, ushort workers)
    {
        _noticeQueue = queue;
        _workers = workers;
    }

    private void WhenRegisteringTheReceiverInCode()
    {
        _error = Record.Exception(() => new ServiceCollection().AddRoute66(routes =>
            routes.UseRabbitMq("unused", broker =>
            {
                broker.MaxConcurrentMessages = _workers;
                broker.Receive<Notice>().From(_noticeQueue);
            })));
    }

    private void WhenRegisteringTheReceiverFromConfiguration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RabbitMq:ConnectionString"] = "unused",
            ["RabbitMq:MaxConcurrentMessages"] = _workers.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }).Build();

        _error = Record.Exception(() => new ServiceCollection().AddRoute66(configuration,
            routes => routes.UseRabbitMq(broker => broker.Receive<Notice>().From(_noticeQueue))));
    }

    private void WhenConstructingTheReceiveLoop()
    {
        using var connection = Connect();
        _error = Record.Exception(() => new RabbitMqReceiveLoop(connection, _noticeQueue, _workers, _messages, NullLogger.Instance));
    }

    private void ThenTheErrorShouldNameTheConcurrencySetting() =>
        _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain(nameof(Route66RabbitMqOptions.MaxConcurrentMessages), Case.Sensitive);

    private void ThenTheLoopShouldRejectTheWorkerCount() =>
        _error.ShouldBeOfType<ArgumentOutOfRangeException>().ParamName.ShouldBe("maxConcurrentMessages");

    private static Task GivenASingleWorkerIsListening(RabbitMqReceiveLoop loop) => loop.StartAsync();

    private static Task WhenANoticeArrives(TestChannel channel, string messageId, ulong deliveryTag) =>
        DeliverAsync(channel, messageId: messageId, deliveryTag: deliveryTag);

    private static void ThenTheChannelShouldUseOneWorkerAndOnePrefetch(TestChannel channel)
    {
        channel.Concurrency.ShouldBe((ushort)1);
        channel.Prefetch.ShouldBe((ushort)1);
    }

    private void ThenTheNoticeShouldBeProcessedAndAcknowledged(TestChannel channel, string messageId, ulong deliveryTag)
    {
        _recorder.MessageId.ShouldBe(messageId);
        channel.Acknowledged.ShouldBe(deliveryTag);
    }

    private static async Task ThenStoppingTheLoopShouldDisposeTheChannelOnce(RabbitMqReceiveLoop loop, TestChannel channel)
    {
        await loop.StopAsync();
        channel.Disposals.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnconfiguredDeliveryDrainsUnlessTheBrokerCancelsIt(bool brokerCancels)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _recorder.OnNotice = token =>
        {
            started.SetResult();
            return finish.Task.WaitAsync(token);
        };
        var channel = new TestChannel();
        using var broker = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource();
        await using var connection = Connect(channel);
        await using var loop = new RabbitMqReceiveLoop(connection, "notices", 1, _messages, NullLogger.Instance);
        await loop.StartAsync();
        var delivery = DeliverAsync(channel, broker.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var stop = loop.StopAsync(deadline.Token);
            Assert.False(stop.IsCompleted);
            Assert.False(_recorder.Token.IsCancellationRequested);
            if (brokerCancels)
            {
                broker.Cancel();
            }
            else
            {
                finish.SetResult();
            }

            await Task.WhenAll(delivery, stop).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, _recorder.Attempts);
            Assert.Equal(brokerCancels ? 0UL : 17UL, channel.Acknowledged);
            Assert.Equal(brokerCancels, channel.Rejection?.Requeue == true);
        }
        finally
        {
            finish.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StopDrainsRetriesUntilAStopDeadlineExpires(bool expire, bool concurrentStop)
    {
        var clock = new RetryClock();
        var services = new ServiceCollection();
        _recorder.FailFirst = true;
        services.AddSingleton<IEventHandler<Notice>>(_recorder);
        services.AddSingleton<TimeProvider>(clock);
        services.AddRoute66(routes => routes.UseRecoverability<Notice>(options =>
        {
            options.InitialDelay = options.MaxDelay = TimeSpan.FromMinutes(10);
            options.JitterRatio = 0;
            options.MaxRetries = 1;
        }));
        await using var provider = services.BuildServiceProvider();
        var messages = new ReceivedMessageProcessor(new Dictionary<string, Type> { ["notice"] = typeof(Notice) },
            new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>());
        var channel = new TestChannel();
        var restarted = new TestChannel();
        await using var connection = Connect(channel, restarted);
        await using var loop = new RabbitMqReceiveLoop(connection, "notices", 1, messages, NullLogger.Instance);
        await loop.StartAsync();
        var delivery = DeliverAsync(channel);
        var delay = await clock.Pending.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var deadline = new CancellationTokenSource();
        try
        {
            var firstStop = concurrentStop ? loop.StopAsync() : Task.CompletedTask;
            var stop = loop.StopAsync(deadline.Token);
            Assert.Equal(TimeSpan.FromMinutes(10), delay.Duration);
            Assert.False(stop.IsCompleted);
            Assert.False(delivery.IsCompleted);
            Assert.False(_recorder.Token.IsCancellationRequested);
            if (expire)
            {
                deadline.Cancel();
            }
            else
            {
                delay.Elapse();
            }

            await Task.WhenAll(firstStop, stop, delivery).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, channel.Disposals);
            Assert.Equal(expire ? 1 : 2, _recorder.Attempts);
            Assert.Equal(expire ? 0UL : 17UL, channel.Acknowledged);
            if (expire)
            {
                Assert.Equal((17UL, true), channel.Rejection.GetValueOrDefault());
            }
            else
            {
                Assert.Null(channel.Rejection);
            }
        }
        finally
        {
            // Release a stalled delay if the regression reappears, so fixture disposal can still finish.
            if (!delivery.IsCompleted)
            {
                delay.Elapse();
            }
        }

        await loop.StartAsync();
        deadline.Cancel();
        await DeliverAsync(restarted);
        Assert.Equal(17UL, restarted.Acknowledged);
        Assert.False(_recorder.Token.IsCancellationRequested);
    }

    private static Task DeliverAsync(TestChannel channel, CancellationToken cancellationToken = default,
        string messageId = "first", ulong deliveryTag = 17)
    {
        var properties = new BasicProperties
        {
            MessageId = messageId,
            ContentType = "application/json",
            Headers = new Dictionary<string, object?> { ["cloudEvents_type"] = "notice" }
        };
        return channel.Consumer!.HandleBasicDeliverAsync("tag", deliveryTag, false, "", "notices", properties,
            "{}"u8.ToArray(), cancellationToken);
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

    private sealed class RetryClock : TimeProvider
    {
        public TaskCompletionSource<(TimeSpan Duration, Action Elapse)> Pending { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = TimeProvider.System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            Pending.SetResult((dueTime, () => callback(state)));
            return timer;
        }
    }

    private sealed class Recorder : IEventHandler<Notice>
    {
        public string? MessageId { get; private set; }
        public int Attempts { get; private set; }
        public bool FailFirst { get; set; }
        public CancellationToken Token { get; private set; }
        public Func<CancellationToken, Task>? OnNotice { get; set; }

        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken cancellationToken)
        {
            MessageId = context.MessageId;
            Token = cancellationToken;
            if (++Attempts == 1 && FailFirst)
            {
                throw new IOException("Temporary failure");
            }

            return OnNotice?.Invoke(cancellationToken) ?? Task.CompletedTask;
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
        public (ulong DeliveryTag, bool Requeue)? Rejection { get; private set; }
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
                case nameof(IChannel.BasicRejectAsync):
                    Rejection = ((ulong)args[0]!, (bool)args[1]!);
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
