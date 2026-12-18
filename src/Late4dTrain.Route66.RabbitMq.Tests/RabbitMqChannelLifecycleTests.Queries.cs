using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Shouldly;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public partial class RabbitMqChannelLifecycleTests
{
    private sealed class StrictAnswer : IQueryHandler<Ask, bool>
    {
        public Task<bool> HandleAsync(IQueryContext<Ask> context, CancellationToken cancellationToken)
            => Task.FromResult(true);
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task DeniedReplyCannotOpenAPublisherOrBlockApprovedTraffic(bool unknown, Guid id)
    {
        var activations = 0;
        var services = new ServiceCollection();
        services.AddTransient<IQueryHandler<Ask, bool>>(_ => { activations++; return new StrictAnswer(); });
        services.AddRoute66(_ => { });
        await using var provider = services.BuildServiceProvider();
        var options = new Route66RabbitMqOptions { StrictReplies = new() { Queues = ["answers"] } };
        var serializer = new SystemTextJsonMessageSerializer();
        var processor = new ReceivedMessageProcessor(provider.GetMessageTypesByName([typeof(Ask)]), serializer,
            provider.GetRequiredService<HandlerRunner>())
        { Replies = options.Snapshot().Replies };
        var broker = new PublisherBroker();
        await using var connection = broker.GivenPublisher();
        await using var loop = new RabbitMqReceiveLoop(connection, "requests", 1, processor, NullLogger.Instance);
        var envelope = await new MessageEnvelopeFactory(new Uri("urn:caller")).CreateAsync(new Ask(), serializer);
        var channel = new TestChannel();
        var consumer = channel.Open(new CreateChannelOptions(false, false));
        async Task Deliver(ulong tag, string queue)
        {
            var properties = RabbitMqMessageFactory.CreateQueryProperties(envelope, TimeSpan.FromSeconds(2));
            if (unknown && tag == 1) properties.Headers!["cloudEvents_type"] = "unknown";
            properties.ReplyTo = queue;
            await loop.HandleAsync(consumer, new BasicDeliverEventArgs("tag", tag, false, "", "requests",
                properties, envelope.Data, default));
        }

        await Deliver(1, id.ToString());
        channel.Rejection.ShouldBe((1UL, false));
        channel.SettlementAttempts.ShouldBe(1);
        activations.ShouldBe(0);
        broker.Openings.ShouldBe(0);
        await Deliver(2, "answers");
        channel.Acknowledged.ShouldBe(2UL);
        channel.SettlementAttempts.ShouldBe(2);
        activations.ShouldBe(1);
        var answer = broker.Writes.ShouldHaveSingleItem();
        answer.Key.ShouldBe("answers");
        answer.Mandatory.ShouldBeFalse();
    }

    [Theory]
    [AutoData]
    public async Task LateAnswerAfterCancellationCannotCompleteTheNextQuery(string queue)
    {
        var broker = new PublisherBroker();
        await using var connection = broker.GivenPublisher();
        await using var channel = new RabbitMqQueryChannel(connection, new PendingQueries());
        var transport = GivenQueryTransport(channel, queue);
        using var caller = new CancellationTokenSource();
        var cancelled = transport.QueryAsync<Ask, bool>(new Ask(), caller.Token);
        await UntilAsync(() => broker.Published == 1);
        caller.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled.WaitAsync(TimeSpan.FromSeconds(2)));
        channel.Pending.Count.ShouldBe(0);

        var next = transport.QueryAsync<Ask, bool>(new Ask());
        await UntilAsync(() => broker.Published == 2);
        await DeliverAnswer(0, false);
        channel.Pending.Count.ShouldBe(1);
        next.IsCompleted.ShouldBeFalse();
        await DeliverAnswer(1, true);
        (await next.WaitAsync(TimeSpan.FromSeconds(2))).ShouldBeTrue();
        channel.Pending.Count.ShouldBe(0);

        async Task DeliverAnswer(int index, bool result)
        {
            var query = RabbitMqMessageReader.TryRead(broker.Writes[index].Properties, "{}"u8.ToArray(), out _).ShouldNotBeNull();
            var answer = await new MessageEnvelopeFactory(new Uri("urn:kitchen"))
                .CreateAnswerAsync(query, result, new SystemTextJsonMessageSerializer());
            channel.HandleAnswer(RabbitMqMessageFactory.CreateAnswerProperties(answer), answer.Data);
        }
    }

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
