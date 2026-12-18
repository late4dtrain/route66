using AutoFixture.Xunit2;
using System.Diagnostics.Metrics;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Batching;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using Late4dTrain.Route66.Routing;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Shouldly;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public partial class RabbitMqChannelLifecycleTests
{
    private sealed record Work : ICommand;
    private sealed record Ask : IQuery<bool>;

    [Theory]
    [AutoData]
    public async Task RejectedAdmissionsAreNotRecordedAsBrokerAttempts(string destination)
    {
        var metrics = _provider.GetRequiredService<Route66Metrics>();
        using var attempts = new MetricCollector<long>(metrics.Meter, "messaging.client.sent.messages");
        using var rejected = new MetricCollector<long>(metrics.Meter, "route66.admission.rejected");
        using var gate = new DestinationGate("rabbitmq", destination, new BrokerCapacityOptions { MaxInFlight = 1, QueueLimit = 0 },
            metrics, TimeProvider.System);
        var broker = new PublisherBroker();
        await using var connection = broker.GivenPublisher();
        await using var replies = new RabbitMqQueryChannel(connection, new PendingQueries());
        var factory = new MessageEnvelopeFactory(new Uri("urn:publisher"));
        var serializer = new InterceptingSerializer();
        var commands = new RabbitMqCommandTransport(connection, destination, factory, serializer, metrics: metrics) { Gate = gate };
        var events = new RabbitMqEventTransport(connection, destination, "", factory, serializer, metrics: metrics) { Gate = gate };
        var queries = new RabbitMqQueryTransport(replies, destination, factory, serializer, TimeSpan.FromSeconds(1), metrics: metrics) { Gate = gate };
        using var occupying = await gate.EnterAsync(default);
        await Assert.ThrowsAsync<BrokerOverloadedException>(() => commands.SendAsync(new Work()));
        await Assert.ThrowsAsync<BrokerOverloadedException>(() => events.PublishAsync(new Notice()));
        await Assert.ThrowsAsync<BrokerOverloadedException>(() => queries.QueryAsync<Ask, bool>(new Ask()));
        rejected.GetMeasurementSnapshot().Sum(s => s.Value).ShouldBe(3);
        attempts.GetMeasurementSnapshot().ShouldBeEmpty();
        broker.Openings.ShouldBe(0);
    }

    [Theory]
    [InlineData("created")]
    [InlineData("rented")]
    [InlineData("discarded")]
    [InlineData("in_use")]
    [InlineData("rental.duration")]
    public async Task AThrowingPoolListenerCannotLoseAChannelOrPermit(string metric)
    {
        var metrics = _provider.GetRequiredService<Route66Metrics>();
        using var listener = new MeterListener();
        var name = "route66.rabbitmq." + (metric == "rental.duration" ? "channel." : "channels.") + metric;
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter == metrics.Meter && instrument.Name == name) l.EnableMeasurementEvents(instrument);
        };
        var observed = false;
        void Fail()
        {
            observed = true;
            throw new InvalidOperationException("The meter listener failed.");
        }
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => Fail());
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => Fail());
        listener.Start();

        var broker = new PublisherBroker();
        await using var connection = broker.GivenPublisher(metrics: metrics);
        await WhenPublishing(connection);
        await WhenPublishing(connection).WaitAsync(TimeSpan.FromSeconds(5));
        await connection.DisposeAsync();
        observed.ShouldBeTrue();
        broker.Openings.ShouldBe(1);
        broker.Published.ShouldBe(2);
        broker.ThenAllChannelsWereConfirmedAndDisposedOnce();
    }

    [Theory]
    [InlineAutoData("command", true)]
    [InlineAutoData("event", true)]
    [InlineAutoData("event", false)]
    public async Task OneExclusiveChannelPublishesAnOrderedBatch(string kind, bool mandatory, Guid correlation)
    {
        var broker = new PublisherBroker();
        await using var connection = broker.GivenPublisher(0);
        var router = GivenBatchRouter(connection, mandatory);
        var ids = Enumerable.Range(0, 3).Select(i => new MessageMetadata($"id-{i}", correlation.ToString(), "cause")).ToArray();
        var outcomes = kind == "command"
            ? await router.SendBatchAsync(ids.Select(id => new BatchItem<Work>(new Work(), id)).ToArray())
            : await router.PublishBatchAsync(ids.Select(id => new BatchItem<Notice>(new Notice(), id)).ToArray());
        broker.Openings.ShouldBe(1);
        broker.ThenAllChannelsWereConfirmedAndDisposedOnce();
        for (var i = 0; i < ids.Length; i++)
        {
            outcomes[i].Status.ShouldBe(BatchStatus.Confirmed);
            outcomes[i].MessageId.ShouldBe(ids[i].MessageId);
            var write = broker.Writes[i];
            write.Exchange.ShouldBe(kind == "command" ? "" : "events");
            write.Key.ShouldBe(kind == "command" ? "work" : "notice");
            write.Mandatory.ShouldBe(mandatory);
            write.Properties.MessageId.ShouldBe(ids[i].MessageId);
            write.Properties.CorrelationId.ShouldBe(ids[i].CorrelationId);
            write.Properties.Headers!["cloudEvents_causationid"].ShouldBe("cause");
        }
    }

    [Theory]
    [InlineData("cancel", BatchStatus.Unknown)]
    [InlineData("return", BatchStatus.Failed)]
    [InlineData("nack", BatchStatus.Failed)]
    [InlineData("timeout", BatchStatus.Unknown)]
    public async Task BatchStopsAtTheFirstNegativeOrUnknownConfirmation(string fault, BatchStatus expected)
    {
        var metrics = _provider.GetRequiredService<Route66Metrics>();
        using var attempts = new MetricCollector<long>(metrics.Meter, "messaging.client.sent.messages");
        using var durations = new MetricCollector<double>(metrics.Meter, "messaging.client.operation.duration");
        using var cancellation = new CancellationTokenSource();
        var broker = new PublisherBroker
        {
            Confirm = number =>
            {
                if (number != 2) return Task.CompletedTask;
                if (fault == "cancel") cancellation.Cancel();
                return fault switch
                {
                    "cancel" => throw new OperationCanceledException(cancellation.Token),
                    "timeout" => throw new TimeoutException(),
                    _ => throw new PublishException(2, fault == "return")
                };
            }
        };
        await using var connection = broker.GivenPublisher();
        var items = Enumerable.Range(0, 3).Select(_ => new BatchItem<Work>(new Work())).ToArray();
        var send = GivenBatchRouter(connection).SendBatchAsync(items, cancellationToken: cancellation.Token);
        var outcomes = fault == "cancel"
            ? (await Assert.ThrowsAsync<BatchCanceledException>(() => send)).Outcomes
            : await send;
        broker.Published.ShouldBe(2);
        attempts.GetMeasurementSnapshot().Sum(item => item.Value).ShouldBe(2);
        durations.GetMeasurementSnapshot().Count.ShouldBe(2);
        attempts.GetMeasurementSnapshot()[1].Tags.Any(tag => tag.Key == "error.type").ShouldBeTrue();
        broker.Channels.Single().Disposals.ShouldBe(1);
        outcomes.Select(o => o.Status).ShouldBe(new[] { BatchStatus.Confirmed, expected, BatchStatus.Unattempted });
        outcomes.Select(o => o.MessageId).ShouldBe(items.Select(item => item.Metadata.MessageId));
    }

    [Theory]
    [InlineData("short-string")]
    [InlineData("frame")]
    [InlineData("encoded")]
    public async Task FullBatchPreflightRejectsOversizePropertiesWithoutAnyWrites(string reason)
    {
        var broker = new PublisherBroker { FrameMax = reason == "frame" ? 128u : 131072u };
        await using var connection = broker.GivenPublisher();
        var lastId = reason == "short-string" ? new string('é', 128) : "last";
        BatchItem<Work>[] items = [new(new Work()), new(new Work(), new MessageMetadata(lastId, "correlation", null))];
        var limits = new BatchLimits(maxBytes: reason == "encoded" ? 100 : 4096);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => GivenBatchRouter(connection).SendBatchAsync(items, limits));
        broker.Published.ShouldBe(0);
        if (reason != "frame") broker.Openings.ShouldBe(0);
    }

    [Theory]
    [InlineData("return", false)]
    [InlineData("timeout", true)]
    [InlineData("disconnect", true)]
    [InlineData("caller", false)]
    public async Task CircuitUsesOnlyBrokerFailuresAndAdmissionPrecedesSerialization(string fault, bool opens)
    {
        using var gate = new DestinationGate("rabbitmq", "work", new BrokerCapacityOptions
        {
            FailureThreshold = 1,
            MaxInFlight = 1,
            QueueLimit = 0
        }, Route66Metrics.Shared, TimeProvider.System);
        using var cancellation = new CancellationTokenSource();
        var broker = new PublisherBroker
        {
            Confirm = _ =>
            {
                if (fault == "caller") cancellation.Cancel();
                return fault switch
                {
                    "caller" => throw new OperationCanceledException(cancellation.Token),
                    "timeout" => throw new TimeoutException(),
                    "return" => throw new PublishException(1, true),
                    _ => throw new IOException()
                };
            }
        };
        await using var connection = broker.GivenPublisher();
        var factory = new MessageEnvelopeFactory(new Uri("urn:publisher"));
        var transport = new RabbitMqCommandTransport(connection, "work", factory, new SystemTextJsonMessageSerializer()) { Gate = gate };
        var intercepted = new RabbitMqCommandTransport(connection, "work", factory, new InterceptingSerializer()) { Gate = gate };
        using (await gate.EnterAsync(CancellationToken.None))
        {
            var rejection = await Assert.ThrowsAsync<BrokerOverloadedException>(() => intercepted.SendAsync(new Work()));
            rejection.Reason.ShouldBe("queue_full");
        }
        var failure = await Record.ExceptionAsync(() => transport.SendAsync(new Work(), cancellation.Token));
        failure!.GetType().ShouldBe(fault switch
        {
            "caller" => typeof(OperationCanceledException),
            "timeout" => typeof(TimeoutException),
            "return" => typeof(PublishException),
            _ => typeof(IOException)
        });
        if (opens)
        {
            var rejection = await Assert.ThrowsAsync<BrokerOverloadedException>(() => intercepted.SendAsync(new Work()));
            rejection.Reason.ShouldBe("circuit_open");
        }
        else await Assert.ThrowsAsync<MessageInterceptedException>(() => intercepted.SendAsync(new Work()));
        broker.Published.ShouldBe(1);
    }

    private IBatchRouter GivenBatchRouter(RabbitMqConnection connection, bool mandatory = true)
    {
        var factory = new MessageEnvelopeFactory(new Uri("urn:batch"));
        var serializer = new SystemTextJsonMessageSerializer();
        var metrics = _provider.GetRequiredService<Route66Metrics>();
        return new Route66Router(new Dictionary<Type, ICommandTransport>
        {
            [typeof(Work)] = new RabbitMqCommandTransport(connection, "work", factory, serializer, metrics: metrics)
        }, new Dictionary<Type, IEventTransport>
        {
            [typeof(Notice)] = new RabbitMqEventTransport(connection, "events", "notice", factory, serializer, null, metrics, mandatory)
        }, new Dictionary<Type, IQueryTransport>());
    }

    [Theory]
    [InlineAutoData(0)]
    [InlineAutoData(1)]
    public async Task RecoveryBetweenItemsStopsAnOrderedBatchBeforeReusingTheOldLease(int poolSize, Guid id)
    {
        var broker = new PublisherBroker();
        broker.Confirm = _ => broker.RecoverAsync();
        await using var connection = broker.GivenPublisher(poolSize);
        BatchItem<Work>[] items = [new(new Work(), new MessageMetadata(id.ToString(), "cause", null)), new(new Work())];
        var outcomes = await GivenBatchRouter(connection).SendBatchAsync(items);
        outcomes.Select(o => o.Status).ShouldBe(new[] { BatchStatus.Confirmed, BatchStatus.Unattempted });
        outcomes[1].Error.ShouldBeOfType<IOException>();
        broker.Published.ShouldBe(1);
        broker.ThenAllChannelsWereConfirmedAndDisposedOnce();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueryAndReplyActivityBypassesAnOccupiedPool(bool reply)
    {
        var pending = Signal();
        var broker = new PublisherBroker { Confirm = n => n == 1 ? pending.Task : Task.CompletedTask };
        await using var connection = broker.GivenPublisher();
        var busy = WhenPublishing(connection);
        if (reply)
            await connection.PublishUnpooledAsync(string.Empty, "reply", false, new BasicProperties(), default, default);
        else
            await using (await connection.CreateChannelAsync(new CreateChannelOptions(true, true))) { }
        broker.Openings.ShouldBe(2);
        broker.Channels[1].Disposals.ShouldBe(1);
        pending.SetResult();
        await busy;
    }

    [Fact]
    public async Task ShutdownRetiresALateUncancellableConnectionWithoutWaitingForIt()
    {
        var connecting = Signal();
        var clock = new SupervisionClock();
        var broker = new PublisherBroker { Connecting = connecting.Task };
        await using var connection = broker.GivenPublisher(clock: clock);
        var first = WhenPublishing(connection);
        _ = await clock.NextAsync();
        var stopping = connection.DisposeAsync().AsTask();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
        await clock.AdvanceNextAsync();
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));
        connecting.SetResult();
        await UntilAsync(() => broker.ConnectionDisposals == 1);
        broker.Openings.ShouldBe(0);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task TheCapIncludesPendingCreationsAndUnconfirmedWrites(int size)
    {
        var creating = Signal();
        var confirming = Signal();
        var broker = new PublisherBroker { Opening = creating.Task, Confirm = _ => confirming.Task };
        var metrics = _provider.GetRequiredService<Route66Metrics>();
        var poolMetrics = RabbitMqPublisherMetrics.For(metrics);
        using var rentals = new MetricCollector<long>(poolMetrics.ChannelsRented);
        using var active = new MetricCollector<long>(poolMetrics.ChannelsInUse);
        await using var connection = broker.GivenPublisher(size, metrics: metrics);
        broker.Openings.ShouldBe(0);

        var sends = Enumerable.Range(0, size + 1).Select(_ => WhenPublishing(connection)).ToArray();
        broker.Openings.ShouldBe(size);
        creating.SetResult();
        await UntilAsync(() => broker.Published == size);
        sends[^1].IsCompleted.ShouldBeFalse();
        broker.Openings.ShouldBe(size);
        confirming.SetResult();
        await Task.WhenAll(sends).WaitAsync(TimeSpan.FromSeconds(5));

        broker.Openings.ShouldBe(size);
        rentals.GetMeasurementSnapshot().Sum(x => x.Value).ShouldBe(size + 1);
        active.GetMeasurementSnapshot().Sum(x => x.Value).ShouldBe(0);
        await connection.DisposeAsync();
        broker.ThenAllChannelsWereConfirmedAndDisposedOnce();
    }

    [Theory]
    [InlineData("nack")]
    [InlineData("return")]
    [InlineData("timeout")]
    [InlineData("fault")]
    [InlineData("cancel")]
    public async Task OnlySuccessfullyConfirmedChannelsReturnToThePool(string fault)
    {
        var broker = new PublisherBroker();
        await using var connection = broker.GivenPublisher();
        using var cancellation = new CancellationTokenSource();
        broker.Confirm = _ =>
        {
            if (fault == "cancel") cancellation.Cancel();
            return fault switch
            {
                "cancel" => throw new OperationCanceledException(cancellation.Token),
                "nack" or "return" => throw new PublishException(1, fault == "return"),
                "timeout" => throw new TimeoutException(),
                _ => throw new IOException()
            };
        };
        var error = await Record.ExceptionAsync(() => WhenPublishing(connection, cancellation.Token));
        if (fault == "cancel") error.ShouldBeOfType<OperationCanceledException>();
        else if (fault == "timeout") error.ShouldBeOfType<TimeoutException>();
        else if (fault == "fault") error.ShouldBeOfType<IOException>();
        else error.ShouldBeOfType<PublishException>().IsReturn.ShouldBe(fault == "return");
        broker.Channels.Single().Disposals.ShouldBe(1);

        broker.Confirm = null;
        await WhenPublishing(connection);
        await WhenPublishing(connection);
        broker.Openings.ShouldBe(2);
        await connection.DisposeAsync();
        broker.ThenAllChannelsWereConfirmedAndDisposedOnce();
    }

    [Theory]
    [InlineData("recovered")]
    [InlineData("closed")]
    [InlineData("expired")]
    [InlineData("cancelled")]
    public async Task LateConfirmationsAndStaleIdleEntriesCannotReenterThePool(string condition)
    {
        var pending = Signal();
        var clock = new SupervisionClock();
        var broker = new PublisherBroker { Confirm = _ => pending.Task };
        await using var connection = broker.GivenPublisher(clock: clock);
        using var cancellation = new CancellationTokenSource();
        var first = WhenPublishing(connection, cancellation.Token);
        if (condition == "recovered") await broker.RecoverAsync();
        if (condition == "cancelled") cancellation.Cancel();
        pending.SetResult();
        await first;
        if (condition == "closed") broker.Channels.Single().Open = false;
        if (condition == "expired") clock.Advance(TimeSpan.FromMinutes(2));
        await WhenPublishing(connection);
        broker.Openings.ShouldBe(2);
        broker.Channels[0].Disposals.ShouldBe(1);
        await connection.DisposeAsync();
        broker.ThenAllChannelsWereConfirmedAndDisposedOnce();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancelledOrExpiredWaiterCannotTakeAnotherPublishersChannel(bool cancel)
    {
        var pending = Signal();
        var clock = new SupervisionClock();
        var broker = new PublisherBroker { Confirm = _ => pending.Task };
        await using var connection = broker.GivenPublisher(clock: clock);
        var first = WhenPublishing(connection);
        _ = await clock.NextAsync();
        using var cancellation = new CancellationTokenSource();
        var blocked = WhenPublishing(connection, cancellation.Token);
        if (cancel) cancellation.Cancel();
        else await clock.AdvanceNextAsync();
        var error = await Record.ExceptionAsync(() => blocked.WaitAsync(TimeSpan.FromSeconds(5)));
        if (cancel) error.ShouldBeOfType<OperationCanceledException>();
        else error.ShouldBeOfType<BrokerOverloadedException>().Reason.ShouldBe("channel-timeout");
        pending.SetResult();
        await first;
        await WhenPublishing(connection);
        broker.Openings.ShouldBe(1);
        broker.Published.ShouldBe(2);
    }

    [Fact]
    public async Task AReplacementConnectionInvalidatesAnOlderOutstandingRental()
    {
        var pending = Signal();
        var broker = new PublisherBroker { Confirm = n => n == 1 ? pending.Task : Task.CompletedTask };
        await using var connection = broker.GivenPublisher(size: 2, automaticRecovery: false);
        var first = WhenPublishing(connection);
        broker.IsConnected = false;
        await WhenPublishing(connection);
        broker.ConnectionDisposals.ShouldBe(1);
        pending.SetResult();
        await first;
        broker.Channels[0].Disposals.ShouldBe(1);
        await WhenPublishing(connection);
        broker.Openings.ShouldBe(2);
        await connection.DisposeAsync();
        broker.ThenAllChannelsWereConfirmedAndDisposedOnce();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AbandonedOpeningsRetainTheirPermitUntilTheLateChannelIsRetired(bool cancel)
    {
        var opening = Signal();
        var clock = new SupervisionClock();
        var broker = new PublisherBroker { Opening = opening.Task };
        await using var connection = broker.GivenPublisher(clock: clock);
        using var cancellation = new CancellationTokenSource();
        var first = WhenPublishing(connection, cancellation.Token);
        if (cancel) cancellation.Cancel();
        else await clock.AdvanceNextAsync();
        var error = await Record.ExceptionAsync(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
        if (cancel) error.ShouldBeOfType<TaskCanceledException>();
        else error.ShouldBeOfType<BrokerOverloadedException>().Reason.ShouldBe("channel-timeout");
        var next = WhenPublishing(connection);
        broker.Openings.ShouldBe(1);
        opening.SetResult();
        await next.WaitAsync(TimeSpan.FromSeconds(5));
        broker.Openings.ShouldBe(2);
        broker.Published.ShouldBe(1);
        broker.Channels[0].Disposals.ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShutdownWakesWaitersAndDrainsOrRetiresTheCurrentLeaseOnce(bool force)
    {
        var pending = Signal();
        var clock = new SupervisionClock();
        var broker = new PublisherBroker { Confirm = _ => pending.Task };
        await using var connection = broker.GivenPublisher(clock: clock);
        var first = WhenPublishing(connection);
        var blocked = WhenPublishing(connection);
        _ = await clock.NextAsync(); // One rental timeout per call, both cancelled once disposal begins.
        _ = await clock.NextAsync();
        var stopping = connection.DisposeAsync().AsTask();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => blocked.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => WhenPublishing(connection));
        stopping.IsCompleted.ShouldBeFalse();
        if (force)
        {
            await clock.AdvanceNextAsync();
            await stopping.WaitAsync(TimeSpan.FromSeconds(5));
            broker.Channels.Single().Disposals.ShouldBe(1);
        }
        pending.SetResult();
        await Task.WhenAll(first, stopping).WaitAsync(TimeSpan.FromSeconds(5));
        broker.ThenAllChannelsWereConfirmedAndDisposedOnce();
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static Task WhenPublishing(RabbitMqConnection connection, CancellationToken token = default) =>
        connection.PublishAsync(string.Empty, "work", true, new BasicProperties(), default, token);

    private sealed class PublisherBroker
    {
        private AsyncEventHandler<ShutdownEventArgs>? _shutdown;
        private int _published;
        private int _connectionDisposals;
        public Task Connecting { get; init; } = Task.CompletedTask;
        public bool IsConnected { get; set; }
        public int ConnectionDisposals => Volatile.Read(ref _connectionDisposals);
        public Task Opening { get; init; } = Task.CompletedTask;
        public Func<int, Task>? Confirm { get; set; }
        public int Openings { get; private set; }
        public int Published => Volatile.Read(ref _published);
        public List<PublisherChannel> Channels { get; } = [];
        public List<(string Exchange, string Key, bool Mandatory, BasicProperties Properties)> Writes { get; } = [];
        public uint FrameMax { get; set; } = 131072;

        public RabbitMqConnection GivenPublisher(int size = 1, TimeProvider? clock = null, Route66Metrics? metrics = null,
            bool automaticRecovery = true)
        {
            var connection = Proxy.For<IConnection>((method, args) => method switch
            {
                "get_IsOpen" => IsConnected,
                "get_FrameMax" => FrameMax,
                "add_ConnectionShutdownAsync" => _shutdown += (AsyncEventHandler<ShutdownEventArgs>)args[0]!,
                "remove_ConnectionShutdownAsync" => _shutdown -= (AsyncEventHandler<ShutdownEventArgs>)args[0]!,
                nameof(IConnection.CreateChannelAsync) => OpenAsync((CreateChannelOptions)args[0]!),
                nameof(IConnection.CloseAsync) => Task.CompletedTask,
                nameof(IAsyncDisposable.DisposeAsync) => DisposeConnectionAsync(),
                _ => throw new InvalidOperationException(method)
            });
            var factory = Proxy.For<IConnectionFactory>((method, _) => method == nameof(IConnectionFactory.CreateConnectionAsync)
                ? ConnectAsync(connection) : throw new InvalidOperationException(method));
            return new RabbitMqConnection(factory, publisherPool: new RabbitMqPublisherPoolOptions { Size = size },
                clock: clock, metrics: metrics, automaticRecoveryEnabled: automaticRecovery);
        }

        private async Task<IConnection> ConnectAsync(IConnection connection)
        {
            await Connecting;
            IsConnected = true;
            return connection;
        }

        private ValueTask DisposeConnectionAsync()
        {
            Interlocked.Increment(ref _connectionDisposals);
            return ValueTask.CompletedTask;
        }

        public Task RecoverAsync() =>
            _shutdown?.Invoke(this, new ShutdownEventArgs(ShutdownInitiator.Peer, Constants.ConnectionForced, "test")) ?? Task.CompletedTask;

        private async Task<IChannel> OpenAsync(CreateChannelOptions options)
        {
            var channel = new PublisherChannel(options);
            Channels.Add(channel);
            Openings++;
            await Opening;
            return Proxy.For<IChannel>((method, args) => method switch
            {
                "get_IsOpen" => channel.Open,
                nameof(IChannel.BasicConsumeAsync) => Task.FromResult("reply-consumer"),
                nameof(IChannel.BasicPublishAsync) => PublishAsync(args),
                nameof(IAsyncDisposable.DisposeAsync) => channel.DisposeAsync(),
                _ => throw new InvalidOperationException(method)
            });
        }

        private ValueTask PublishAsync(object?[] args)
        {
            lock (Writes) Writes.Add(((string)args[0]!, (string)args[1]!, (bool)args[2]!, (BasicProperties)args[3]!));
            var number = Interlocked.Increment(ref _published);
            return new ValueTask(Confirm?.Invoke(number) ?? Task.CompletedTask);
        }

        public void ThenAllChannelsWereConfirmedAndDisposedOnce()
        {
            foreach (var channel in Channels)
            {
                channel.Options.PublisherConfirmationsEnabled.ShouldBeTrue();
                channel.Options.PublisherConfirmationTrackingEnabled.ShouldBeTrue();
                channel.Disposals.ShouldBe(1);
            }
        }
    }

    private sealed class PublisherChannel(CreateChannelOptions options)
    {
        public CreateChannelOptions Options => options;
        public bool Open { get; set; } = true;
        public int Disposals { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            Open = false;
            return ValueTask.CompletedTask;
        }
    }
}
