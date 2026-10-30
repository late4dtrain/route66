using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class MessageContextFixture
{
    private static readonly MessageMetadata MakeDinnerMetadata = new("make-dinner-id", "conversation-id", "caused-by-id");
    private static readonly MessageMetadata GetDinnerMetadata = new("get-dinner-id", "conversation-id", null);

    private readonly ScopeRecordingRouter _router = new();
    private MessageContext<MakeDinner>? _context;
    private QueryContext<GetDinner>? _queryContext;

    public void GivenAHandlerContextForMakeDinner()
    {
        _context = new MessageContext<MakeDinner>(new MakeDinner(Guid.NewGuid()), MakeDinnerMetadata, _router);
    }

    public void GivenAQueryContextForGetDinner()
    {
        _queryContext = new QueryContext<GetDinner>(new GetDinner(Guid.NewGuid()), GetDinnerMetadata, _router);
    }

    // As from work the handler handed to a background queue: nothing has set a scope here.
    public void WhenEveryRouterMethodIsCalledOnTheContextOutsideAnyScope()
    {
        var context = _context!;
        var dinnerIsReady = new DinnerIsReady(Guid.NewGuid());

        context.SendAsync(new ServeDinner(Guid.NewGuid())).GetAwaiter().GetResult();
        context.ScheduleSendAsync(new ServeDinner(Guid.NewGuid()), TimeSpan.FromMinutes(1)).GetAwaiter().GetResult();
        context.ScheduleSendAsync(new ServeDinner(Guid.NewGuid()), DateTimeOffset.UtcNow).GetAwaiter().GetResult();
        context.PublishAsync(dinnerIsReady).GetAwaiter().GetResult();
        context.SchedulePublishAsync(dinnerIsReady, TimeSpan.FromMinutes(1)).GetAwaiter().GetResult();
        context.SchedulePublishAsync(dinnerIsReady, DateTimeOffset.UtcNow).GetAwaiter().GetResult();
        context.QueryAsync<GetDinner, string>(new GetDinner(Guid.NewGuid())).GetAwaiter().GetResult();
    }

    public void WhenAnotherQueryIsRunThroughTheQueryContextOutsideAnyScope()
    {
        _queryContext!.QueryAsync<GetDinner, string>(new GetDinner(Guid.NewGuid())).GetAwaiter().GetResult();
    }

    public void ThenEachCallShouldReachTheRouterInsideMakeDinnersScope()
    {
        _router.ScopesSeen.Should().HaveCount(7).And.AllSatisfy(scope =>
        {
            scope.Should().NotBeNull();
            scope!.MessageId.Should().Be("make-dinner-id");
            scope.CorrelationId.Should().Be("conversation-id");
        });
    }

    public void ThenTheQueryShouldReachTheRouterInsideGetDinnersScope()
    {
        var scope = _router.ScopesSeen.Should().ContainSingle().Subject;

        scope.Should().NotBeNull();
        scope!.MessageId.Should().Be("get-dinner-id");
        scope.CorrelationId.Should().Be("conversation-id");
    }

    public void ThenNoScopeShouldBeLeftBehind()
    {
        MessageScope.Current.Should().BeNull();
    }

    public sealed record MakeDinner(Guid DinnerId) : ICommand;

    public sealed record ServeDinner(Guid DinnerId) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    public sealed record GetDinner(Guid DinnerId) : IQuery<string>;

    // Records the scope each call arrives in, which is what the transports would build the message details from.
    private sealed class ScopeRecordingRouter : IRoute66Router
    {
        public List<MessageScope?> ScopesSeen { get; } = new();

        public Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default) where TCommand : ICommand
        {
            ScopesSeen.Add(MessageScope.Current);
            return Task.CompletedTask;
        }

        public Task<ScheduledMessage> ScheduleSendAsync<TCommand>(TCommand message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where TCommand : ICommand
        {
            ScopesSeen.Add(MessageScope.Current);
            return Task.FromResult(new ScheduledMessage("scheduled", deliverAt));
        }

        public Task<ScheduledMessage> ScheduleSendAsync<TCommand>(TCommand message, TimeSpan delay, CancellationToken cancellationToken = default) where TCommand : ICommand
        {
            ScopesSeen.Add(MessageScope.Current);
            return Task.FromResult(new ScheduledMessage("scheduled", DateTimeOffset.UtcNow + delay));
        }

        public Task<bool> CancelScheduledSendAsync<TCommand>(string scheduledMessageId, CancellationToken cancellationToken = default) where TCommand : ICommand
        {
            return Task.FromResult(false);
        }

        public Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
        {
            ScopesSeen.Add(MessageScope.Current);
            return Task.CompletedTask;
        }

        public Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where TEvent : IEvent
        {
            ScopesSeen.Add(MessageScope.Current);
            return Task.FromResult(new ScheduledMessage("scheduled", deliverAt));
        }

        public Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, TimeSpan delay, CancellationToken cancellationToken = default) where TEvent : IEvent
        {
            ScopesSeen.Add(MessageScope.Current);
            return Task.FromResult(new ScheduledMessage("scheduled", DateTimeOffset.UtcNow + delay));
        }

        public Task<bool> CancelScheduledPublishAsync<TEvent>(string scheduledMessageId, CancellationToken cancellationToken = default) where TEvent : IEvent
        {
            return Task.FromResult(false);
        }

        public Task<TResult> QueryAsync<TQuery, TResult>(TQuery message, CancellationToken cancellationToken = default) where TQuery : IQuery<TResult>
        {
            ScopesSeen.Add(MessageScope.Current);
            return Task.FromResult((TResult)(object)"dinner");
        }
    }
}
