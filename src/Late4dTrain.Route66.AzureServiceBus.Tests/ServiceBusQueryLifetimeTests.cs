using AutoFixture.Xunit2;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Shouldly;
using static Late4dTrain.Route66.AzureServiceBus.Tests.ServiceBusFluentReceiveTests;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class ServiceBusQueryLifetimeTests
{
    [Theory]
    [AutoData]
    public async Task StartupConsumesTheTotalBudgetAndLateSendFailureCannotLeakTheWaiter(Guid session)
    {
        await using var client = new ServiceBusClient(ConnectionString);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processor = new UnstartedSessionProcessor(client, "answers") { StartHeldUntil = start };
        var clock = new QueryClock();
        var limits = new BrokerQueryOptions { TotalTimeout = TimeSpan.FromMilliseconds(30), MaxPending = 1 };
        var pending = new PendingQueries(null, null, limits, clock);
        await using var answers = new ServiceBusAnswerReceiver(processor, session.ToString(), pending);
        var sender = new RecordingSender();
        var transport = GivenTransport(sender, answers);
        var asking = transport.QueryAsync<FindOrder, int>(new FindOrder());
        await processor.StartRequested.Task.WaitAsync(TimeSpan.FromSeconds(2));
        clock.Advance(12);
        start.SetResult();
        var sent = await sender.Sent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        sent.TimeToLive.ShouldBe(TimeSpan.FromMilliseconds(18));
        pending.Count.ShouldBe(1);
        clock.Advance(18);
        clock.Expire();
        var error = await Assert.ThrowsAsync<QueryTimeoutException>(() => asking.WaitAsync(TimeSpan.FromSeconds(2)));
        error.MessageId.ShouldBe(sent.MessageId);
        pending.Count.ShouldBe(0);
        await Assert.ThrowsAsync<BrokerOverloadedException>(() => transport.QueryAsync<FindOrder, int>(new FindOrder()));
        sender.Completed.SetException(new IOException("late failure"));
    }

    [Theory]
    [AutoData]
    public async Task OutstandingAnswersHaveASeparateBoundAndShutdownWakesTheCaller(Guid session)
    {
        await using var client = new ServiceBusClient(ConnectionString);
        var processor = new UnstartedSessionProcessor(client, "answers");
        var pending = new PendingQueries(null, null, new BrokerQueryOptions { MaxPending = 1 }, null);
        await using var answers = new ServiceBusAnswerReceiver(processor, session.ToString(), pending);
        await answers.EnsureStartedAsync();
        var sender = new RecordingServiceBusSender();
        var transport = GivenTransport(sender, answers);
        var first = transport.QueryAsync<FindOrder, int>(new FindOrder());
        var error = await Assert.ThrowsAsync<BrokerOverloadedException>(() => transport.QueryAsync<FindOrder, int>(new FindOrder()));
        error.Reason.ShouldBe("pending_queries");
        sender.SentMessages.ShouldHaveSingleItem();
        await answers.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => first);
        pending.Count.ShouldBe(0);
    }

    [Theory]
    [AutoData]
    public async Task ShutdownRetiresAStalledStartupAndObservesItsLateFailure(Guid session)
    {
        await using var client = new ServiceBusClient(ConnectionString);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processor = new UnstartedSessionProcessor(client, "answers") { StartHeldUntil = start };
        var clock = new QueryClock();
        var limits = new BrokerQueryOptions { ShutdownTimeout = TimeSpan.FromMilliseconds(30) };
        var pending = new PendingQueries(null, null, limits, clock);
        await using var answers = new ServiceBusAnswerReceiver(processor, session.ToString(), pending);
        var sender = new RecordingServiceBusSender();
        var asking = GivenTransport(sender, answers).QueryAsync<FindOrder, int>(new FindOrder());
        var starting = answers.EnsureStartedAsync();
        try
        {
            await processor.StartRequested.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var stopping = answers.DisposeAsync().AsTask();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => asking.WaitAsync(TimeSpan.FromSeconds(2)));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => starting.WaitAsync(TimeSpan.FromSeconds(2)));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => answers.EnsureStartedAsync());
            clock.Advance(30);
            clock.Expire();
            await stopping.WaitAsync(TimeSpan.FromSeconds(2));
            await processor.Closed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            processor.StartCount.ShouldBe(1);
            pending.Count.ShouldBe(0);
            sender.SentMessages.ShouldBeEmpty();
        }
        finally
        {
            start.SetException(new IOException("late startup failure"));
        }
    }

    [Theory]
    [AutoData]
    public async Task CancellationCanLeaveSynchronousSessionStartupForTheNextCaller(Guid session)
    {
        await using var client = new ServiceBusClient(ConnectionString);
        using var resume = new ManualResetEventSlim();
        using var caller = new CancellationTokenSource();
        var processor = new UnstartedSessionProcessor(client, "answers") { BeforeReturningStartupTask = resume };
        await using var answers = new ServiceBusAnswerReceiver(processor, session.ToString(), new PendingQueries());
        var sender = new RecordingServiceBusSender();
        var transport = GivenTransport(sender, answers);
        var asking = Task.Run(() => transport.QueryAsync<FindOrder, int>(new FindOrder(), caller.Token));
        try
        {
            // Both caller and receiver queue work before the simulated SDK stall. Measure cancellation only after startup.
            await processor.StartRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
            caller.Cancel();
            var error = await Assert.ThrowsAsync<OperationCanceledException>(() => asking.WaitAsync(TimeSpan.FromSeconds(2)));
            error.CancellationToken.ShouldBe(caller.Token);
        }
        finally
        {
            resume.Set();
        }
        await answers.EnsureStartedAsync().WaitAsync(TimeSpan.FromSeconds(2));
        processor.StartCount.ShouldBe(1);
        sender.SentMessages.ShouldBeEmpty();
    }

    [Theory]
    [AutoData]
    public async Task OneCallerCanLeaveSharedStartupWithoutInterruptingTheNext(Guid session)
    {
        await using var client = new ServiceBusClient(ConnectionString);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processor = new UnstartedSessionProcessor(client, "answers") { StartHeldUntil = start };
        await using var answers = new ServiceBusAnswerReceiver(processor, session.ToString(), new PendingQueries());
        var sender = new RecordingSender();
        sender.Completed.SetResult();
        var transport = GivenTransport(sender, answers);
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var leaving = transport.QueryAsync<FindOrder, int>(new FindOrder(), first.Token);
        var staying = transport.QueryAsync<FindOrder, int>(new FindOrder(), second.Token);
        try
        {
            first.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => leaving.WaitAsync(TimeSpan.FromSeconds(2)));
            sender.Sent.Task.IsCompleted.ShouldBeFalse();
            start.SetResult();
            await sender.Sent.Task.WaitAsync(TimeSpan.FromSeconds(2));
            processor.StartCount.ShouldBe(1);
            answers.Pending.Count.ShouldBe(1);
        }
        finally
        {
            start.TrySetResult();
            second.Cancel();
        }
        await Assert.ThrowsAsync<OperationCanceledException>(() => staying);
        answers.Pending.Count.ShouldBe(0);
    }

    private static ServiceBusQueryTransport GivenTransport(ServiceBusSender sender, ServiceBusAnswerReceiver answers) =>
        new(sender, answers, new MessageEnvelopeFactory(new Uri("urn:orders")), new SystemTextJsonMessageSerializer(),
            TimeSpan.FromSeconds(30));

    private sealed class RecordingSender : ServiceBusSender
    {
        public override string EntityPath => "questions";
        public TaskCompletionSource<ServiceBusMessage> Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task SendMessageAsync(ServiceBusMessage message, CancellationToken cancellationToken = default)
        {
            Sent.SetResult(message);
            return Completed.Task;
        }
    }

    private sealed class QueryClock : TimeProvider
    {
        private long _timestamp;
        private Action? _expire;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        public void Advance(int milliseconds) => Interlocked.Add(ref _timestamp, TimeSpan.FromMilliseconds(milliseconds).Ticks);
        public void Expire() => _expire!();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _expire ??= () => callback(state);
            return System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }
}
