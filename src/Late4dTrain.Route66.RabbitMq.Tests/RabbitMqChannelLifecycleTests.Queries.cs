using AutoFixture.Xunit2;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Shouldly;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public partial class RabbitMqChannelLifecycleTests
{
    [Theory]
    [AutoData]
    public async Task ExpiryBeforeHandoffDoesNotOpenTheDestinationCircuit(string queue)
    {
        var acquired = Signal();
        var clock = new SupervisionClock();
        var broker = new PublisherBroker { Opening = acquired.Task };
        var limits = new BrokerQueryOptions { TotalTimeout = TimeSpan.FromMilliseconds(30) };
        await using var connection = broker.GivenPublisher();
        await using var channel = new RabbitMqQueryChannel(connection, new PendingQueries(null, null, limits, clock));
        var transport = GivenQueryTransport(channel, queue);
        using var gate = new DestinationGate("rabbitmq", queue, new BrokerCapacityOptions { FailureThreshold = 1 },
            Route66Metrics.Shared, clock);
        transport.Gate = gate;
        var asking = transport.QueryAsync<Ask, bool>(new Ask());
        await UntilAsync(() => broker.Openings == 1);
        // The clock reaches the deadline before the timer callback runs.
        clock.Advance(limits.TotalTimeout.Value);
        acquired.SetResult();
        await Assert.ThrowsAsync<QueryTimeoutException>(() => asking.WaitAsync(TimeSpan.FromSeconds(2)));
        broker.Published.ShouldBe(0);
        using var next = await gate.EnterAsync(default);
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public async Task TotalDeadlineIncludesBlockedChannelAcquisitionAndConfirmation(bool opening, string queue)
    {
        var held = Signal();
        var clock = new SupervisionClock();
        var broker = new PublisherBroker
        {
            Opening = opening ? held.Task : Task.CompletedTask,
            Confirm = _ => opening ? Task.CompletedTask : held.Task
        };
        var budget = TimeSpan.FromMilliseconds(30);
        var limits = new BrokerQueryOptions { TotalTimeout = budget, MaxPending = 1 };
        await using var connection = broker.GivenPublisher();
        await using var channel = new RabbitMqQueryChannel(connection, new PendingQueries(null, null, limits, clock));
        var transport = GivenQueryTransport(channel, queue);
        var asking = transport.QueryAsync<Ask, bool>(new Ask());
        try
        {
            await UntilAsync(() => opening ? broker.Openings == 1 : broker.Published == 1);
            var overloaded = await Assert.ThrowsAsync<BrokerOverloadedException>(() => transport.QueryAsync<Ask, bool>(new Ask()));
            overloaded.Reason.ShouldBe("pending_queries");
            clock.Advance(budget);
            await clock.AdvanceNextAsync();
            var error = await Assert.ThrowsAsync<QueryTimeoutException>(() => asking.WaitAsync(TimeSpan.FromSeconds(2)));
            error.Timeout.ShouldBe(budget);
            channel.Pending.Count.ShouldBe(0);
            // There is no live answer registration, but the SDK call still occupies its slot.
            await Assert.ThrowsAsync<BrokerOverloadedException>(() => transport.QueryAsync<Ask, bool>(new Ask()));
            if (!opening) error.MessageId.ShouldBe(broker.Writes.Single().Properties.MessageId);
        }
        finally
        {
            held.TrySetResult();
        }
        await channel.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        broker.Published.ShouldBe(opening ? 0 : 1);
        broker.ThenAllChannelsWereConfirmedAndDisposedOnce();
    }

    [Theory]
    [AutoData]
    public async Task ExpirationIsComputedAfterChannelCreationAndReplyWaitUsesTheSameDeadline(string queue)
    {
        var acquired = Signal();
        var clock = new SupervisionClock();
        var broker = new PublisherBroker { Opening = acquired.Task };
        await using var connection = broker.GivenPublisher();
        var limits = new BrokerQueryOptions { TotalTimeout = TimeSpan.FromMilliseconds(30) };
        await using var channel = new RabbitMqQueryChannel(connection, new PendingQueries(null, null, limits, clock));
        var asking = GivenQueryTransport(channel, queue).QueryAsync<Ask, bool>(new Ask());
        await UntilAsync(() => broker.Openings == 1);
        clock.Advance(TimeSpan.FromMilliseconds(12));
        acquired.SetResult();
        await UntilAsync(() => broker.Published == 1);
        var expiry = await clock.NextAsync();
        _ = await clock.NextAsync(); // Reply wait has begun.
        broker.Writes.Single().Properties.Expiration.ShouldBe("18");
        clock.Advance(TimeSpan.FromMilliseconds(18));
        expiry();
        await Assert.ThrowsAsync<QueryTimeoutException>(() => asking.WaitAsync(TimeSpan.FromSeconds(2)));
        channel.Pending.Count.ShouldBe(0);
    }

    [Theory]
    [AutoData]
    public async Task ShutdownRetiresAStalledPublisherOnceAndWakesBlockedQueries(string queue)
    {
        var held = Signal();
        var clock = new SupervisionClock();
        var broker = new PublisherBroker { Confirm = _ => held.Task };
        var limits = new BrokerQueryOptions { ShutdownTimeout = TimeSpan.FromMilliseconds(20) };
        await using var connection = broker.GivenPublisher();
        await using var channel = new RabbitMqQueryChannel(connection, new PendingQueries(null, null, limits, clock));
        var transport = GivenQueryTransport(channel, queue);
        var first = transport.QueryAsync<Ask, bool>(new Ask());
        using var caller = new CancellationTokenSource();
        var second = transport.QueryAsync<Ask, bool>(new Ask(), caller.Token);
        channel.Pending.Count.ShouldBe(2);
        try
        {
            caller.Cancel();
            var stopping = channel.DisposeAsync().AsTask();
            await Assert.ThrowsAsync<OperationCanceledException>(() => second.WaitAsync(TimeSpan.FromSeconds(2)));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => first.WaitAsync(TimeSpan.FromSeconds(2)));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => transport.QueryAsync<Ask, bool>(new Ask()));
            channel.Pending.Count.ShouldBe(0);
            stopping.IsCompleted.ShouldBeFalse();
            clock.Advance(limits.ShutdownTimeout);
            await clock.AdvanceNextAsync();
            await stopping.WaitAsync(TimeSpan.FromSeconds(2));
            await UntilAsync(() => broker.Channels.Single().Disposals == 1);
        }
        finally
        {
            held.TrySetResult();
        }
        await channel.DisposeAsync();
        broker.Published.ShouldBe(1);
        broker.ThenAllChannelsWereConfirmedAndDisposedOnce();
    }

    [Theory]
    [AutoData]
    public async Task CancellationRemovesPendingAnswerEvenIfPublishIgnoresItsToken(string queue)
    {
        var held = Signal();
        var broker = new PublisherBroker { Confirm = _ => held.Task };
        await using var connection = broker.GivenPublisher();
        await using var channel = new RabbitMqQueryChannel(connection, new PendingQueries());
        var transport = GivenQueryTransport(channel, queue);
        using var caller = new CancellationTokenSource();
        var asking = transport.QueryAsync<Ask, bool>(new Ask(), caller.Token);
        try
        {
            channel.Pending.Count.ShouldBe(1);
            caller.Cancel();
            var error = await Assert.ThrowsAsync<OperationCanceledException>(() => asking.WaitAsync(TimeSpan.FromSeconds(2)));
            error.CancellationToken.ShouldBe(caller.Token);
            channel.Pending.Count.ShouldBe(0);
            broker.Published.ShouldBe(1);
        }
        finally
        {
            held.TrySetResult();
        }
    }

    private static RabbitMqQueryTransport GivenQueryTransport(RabbitMqQueryChannel channel, string queue) =>
        new(channel, queue, new MessageEnvelopeFactory(new Uri("urn:orders")), new SystemTextJsonMessageSerializer(),
            TimeSpan.FromSeconds(30));
}
