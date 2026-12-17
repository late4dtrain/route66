using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Batching;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Routing;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class BatchRouterTests
{
    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void InterruptedSendsKeepOriginalIdentitiesAndProgress(bool cancel, BatchFixture fixture)
    {
        this.Given(_ => fixture.GivenThreeItems())
            .When(_ => fixture.WhenTheSecondSendIsInterrupted(cancel))
            .Then(_ => fixture.ThenTheFirstIsConfirmedAndTheSecondUnknown())
            .And(_ => fixture.AndTheThirdIsUnattempted())
            .BDDfy();
    }

    [Theory, AutoData]
    public async Task InvalidInputFailsBeforeTheFirstSend(string id)
    {
        var endpoint = new Publisher();
        var router = Router(endpoint);
        var item = new BatchItem<Notice>(new(), new MessageMetadata(id, "group", null));
        var invalid = new BatchItem<Notice>(new(), new MessageMetadata("invalid\ud800", "group", null));
        await Should.ThrowAsync<ArgumentException>(() => router.PublishBatchAsync(new[] { item, item }));
        await Should.ThrowAsync<ArgumentException>(() => router.PublishBatchAsync(new[] { item, invalid }));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => router.PublishBatchAsync(new[] { item, invalid }, new BatchLimits(1)));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => router.PublishBatchAsync(new[] { item }, new BatchLimits(maxBytes: 1)));
        await Should.ThrowAsync<OperationCanceledException>(() => router.PublishBatchAsync(new[] { item }, cancellationToken: new(true)));
        endpoint.Sends.ShouldBe(0);
    }

    [Theory, AutoData]
    public async Task NestedConversationCannotConvertARestoredIdentityIntoABatch(string conversation)
    {
        var endpoint = new Publisher();
        var router = Router(endpoint);
        var item = new BatchItem<Notice>(new());
        using (MessageScope.BeginSendingAs(item.Metadata))
        using (MessageScope.BeginConversation(conversation))
            await Assert.ThrowsAsync<InvalidOperationException>(() => router.PublishBatchAsync(new[] { item }));
        endpoint.Sends.ShouldBe(0);
    }

    [Theory, AutoData]
    public async Task SuppressingIndividualCaptureDoesNotPermitTopLevelBatches(string conversation)
    {
        var endpoint = new Publisher();
        var router = Router(endpoint);
        using (MessageScope.BeginConversation(conversation))
        using (OutgoingCaptureScope.Enter(router, endpoint))
        using (OutgoingCaptureScope.Suppress())
            await Assert.ThrowsAsync<InvalidOperationException>(() => router.PublishBatchAsync(new[] { new BatchItem<Notice>(new()) }));
        endpoint.Sends.ShouldBe(0);
    }

    [Theory, AutoData]
    public async Task AnotherRouterOrANestedConversationCannotBypassCapture(string correlation)
    {
        var endpoint = new Publisher();
        var router = Router(endpoint);
        var items = new[] { new BatchItem<Notice>(new()) };
        using (OutgoingCaptureScope.Enter(Router(endpoint), endpoint))
            await Should.ThrowAsync<InvalidOperationException>(() => router.PublishBatchAsync(items));
        using (MessageScope.BeginHandling(items[0].Metadata))
        using (MessageScope.BeginConversation(correlation))
            await Should.ThrowAsync<InvalidOperationException>(() => router.PublishBatchAsync(items));
        using (MessageScope.BeginSendingAs(items[0].Metadata))
            await Should.ThrowAsync<InvalidOperationException>(() => router.PublishBatchAsync(items));
        endpoint.Sends.ShouldBe(0);
        using (MessageScope.BeginConversation(correlation))
            (await router.PublishBatchAsync(items)).Single().Status.ShouldBe(BatchStatus.Confirmed);
    }

    private sealed record Notice : IEvent;
    private static Route66Router Router(Publisher publisher) => new(new Dictionary<Type, ICommandTransport>(),
        new Dictionary<Type, IEventTransport> { [typeof(Notice)] = publisher }, new Dictionary<Type, IQueryTransport>());

    private sealed class Publisher : IEventTransport, IBatchTransport, IOutgoingMessageCapture
    {
        public int Sends { get; private set; }
        public CancellationTokenSource? Cancel { get; set; }

        public Task SendBatchAsync<T>(BatchDispatch<T> batch, CancellationToken token) where T : IMessage
        {
            batch.AddEncodedBytes(2);
            batch.BeginSend(0);
            Sends++;
            batch.Confirm(0);
            if (batch.Count == 1) return Task.CompletedTask;
            batch.BeginSend(1);
            Cancel?.Cancel();
            token.ThrowIfCancellationRequested();
            throw new TimeoutException();
        }

        public void Send<T>(T message, CancellationToken token) where T : ICommand => throw new NotSupportedException();
        public void Publish<T>(T message, CancellationToken token) where T : IEvent => throw new NotSupportedException();
        public Task PublishAsync<T>(T message, CancellationToken token) where T : IEvent => throw new NotSupportedException();
        public Task<ScheduledMessage> SchedulePublishAsync<T>(T message, DateTimeOffset at, CancellationToken token)
            where T : IEvent => throw new NotSupportedException();
        public Task<bool> CancelScheduledPublishAsync<T>(string id, CancellationToken token)
            where T : IEvent => throw new NotSupportedException();
    }

    public sealed class BatchFixture
    {
        private BatchItem<Notice>[] _items = null!;
        private IReadOnlyList<BatchOutcome> _results = null!;

        public void GivenThreeItems() => _items = Enumerable.Range(0, 3).Select(_ => new BatchItem<Notice>(new())).ToArray();

        public async Task WhenTheSecondSendIsInterrupted(bool cancel)
        {
            using var source = new CancellationTokenSource();
            var router = Router(new Publisher { Cancel = cancel ? source : null });
            var send = router.PublishBatchAsync(_items, cancellationToken: source.Token);
            if (!cancel) _results = await send;
            else
            {
                var error = (await Record.ExceptionAsync(() => send)).ShouldBeOfType<BatchCanceledException>();
                error.CancellationToken.ShouldBe(source.Token);
                _results = error.Outcomes;
            }
        }

        public void ThenTheFirstIsConfirmedAndTheSecondUnknown()
        {
            _results.Select(r => r.MessageId).ShouldBe(_items.Select(i => i.Metadata.MessageId));
            _results.Select(r => r.Index).ShouldBe(new[] { 0, 1, 2 });
            _results[0].Status.ShouldBe(BatchStatus.Confirmed);
            _results[0].Error.ShouldBeNull();
            _results[1].Status.ShouldBe(BatchStatus.Unknown);
            _results[1].Error.ShouldNotBeNull();
        }

        public void AndTheThirdIsUnattempted() => _results[2].Status.ShouldBe(BatchStatus.Unattempted);
    }
}
