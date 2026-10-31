using System.Collections.Concurrent;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.InProcess.Tests.Fixtures;

// What MakeDinnerHandler does after recording its context.
public enum FollowUp
{
    None,
    PublishThroughContext,
    PublishThroughInjectedRouter,
    QueryThroughContext
}

public class InProcessMessageContextFixture
{
    private const string ConversationFromRequest = "conversation-from-request";

    private readonly ContextRecorder _recorder = new();
    private ServiceProvider? _serviceProvider;
    private MessageScope? _scopeAfterDispatch;

    public void GivenHandlersThatRecordTheirContextAreRegistered()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_recorder);
        services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        services.AddTransient<IEventHandler<DinnerIsReady>, DinnerIsReadyAuditHandler>();
        services.AddTransient<IEventHandler<DinnerIsReady>, DinnerIsReadyProjectionHandler>();
        services.AddTransient<IQueryHandler<GetDinner, string>, GetDinnerHandler>();

        services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.Receive<MakeDinner>().FromLocal();
                inProcessOptions.Receive<DinnerIsReady>().FromLocal();
                inProcessOptions.Receive<GetDinner>().FromLocal();
            });
        });

        _serviceProvider = services.BuildServiceProvider();
    }

    public void WhenSendingMakeDinner(FollowUp followUp)
    {
        Router.SendAsync(new MakeDinner(Guid.NewGuid(), followUp)).GetAwaiter().GetResult();
        _scopeAfterDispatch = MessageScope.Current;
    }

    public void WhenSendingMakeDinnerTwice(FollowUp followUp)
    {
        WhenSendingMakeDinner(followUp);
        WhenSendingMakeDinner(followUp);
    }

    public void WhenSendingMakeDinnerInAConversationBegunAtAnEntryPoint()
    {
        using (MessageScope.BeginConversation(ConversationFromRequest))
        {
            Router.SendAsync(new MakeDinner(Guid.NewGuid(), FollowUp.None)).GetAwaiter().GetResult();
        }
    }

    public void WhenPublishingDinnerIsReady()
    {
        Router.PublishAsync(new DinnerIsReady(Guid.NewGuid())).GetAwaiter().GetResult();
        _scopeAfterDispatch = MessageScope.Current;
    }

    public void WhenQueryingGetDinner()
    {
        Router.QueryAsync<GetDinner, string>(new GetDinner(Guid.NewGuid())).GetAwaiter().GetResult();
        _scopeAfterDispatch = MessageScope.Current;
    }

    public void ThenEachCommandShouldStartItsOwnConversation()
    {
        var commands = Recorded(nameof(MakeDinnerHandler));

        commands.Should().HaveCount(2);
        commands.Select(command => command.MessageId).Should().OnlyHaveUniqueItems();
        commands.Should().AllSatisfy(command =>
        {
            command.Message.Should().BeOfType<MakeDinner>();
            command.CorrelationId.Should().Be(command.MessageId);
            command.CausationId.Should().BeNull();
        });
    }

    public void ThenBothEventHandlersShouldHaveSeenTheSameMessage()
    {
        var events = Recorded(nameof(DinnerIsReadyAuditHandler)).Concat(Recorded(nameof(DinnerIsReadyProjectionHandler))).ToList();

        events.Should().HaveCount(2);
        events.Select(@event => @event.MessageId).Distinct().Should().ContainSingle();
        events.Select(@event => @event.Message).Distinct().Should().ContainSingle();
    }

    public void ThenTheQueryHandlerShouldHaveSeenTheQueryInANewConversation()
    {
        var query = Recorded(nameof(GetDinnerHandler)).Should().ContainSingle().Subject;

        query.Message.Should().BeOfType<GetDinner>();
        query.CorrelationId.Should().Be(query.MessageId);
        query.CausationId.Should().BeNull();
    }

    public void ThenTheEventShouldContinueTheCommandsConversation()
    {
        var command = Recorded(nameof(MakeDinnerHandler)).Should().ContainSingle().Subject;
        var events = Recorded(nameof(DinnerIsReadyAuditHandler));

        events.Should().ContainSingle().Which.Should().Match<RecordedContext>(@event =>
            @event.CorrelationId == command.CorrelationId
            && @event.CausationId == command.MessageId
            && @event.MessageId != command.MessageId);
    }

    public void ThenTheQueryShouldContinueTheCommandsConversation()
    {
        var command = Recorded(nameof(MakeDinnerHandler)).Should().ContainSingle().Subject;

        Recorded(nameof(GetDinnerHandler)).Should().ContainSingle().Which.Should().Match<RecordedContext>(query =>
            query.CorrelationId == command.CorrelationId && query.CausationId == command.MessageId);
    }

    public void ThenTheCommandShouldBeInThatConversationWithoutACause()
    {
        var command = Recorded(nameof(MakeDinnerHandler)).Should().ContainSingle().Subject;

        command.CorrelationId.Should().Be(ConversationFromRequest);
        command.CausationId.Should().BeNull();
    }

    public void ThenNoScopeShouldBeLeftBehind()
    {
        _scopeAfterDispatch.Should().BeNull();
    }

    private IRoute66Router Router => _serviceProvider!.GetRequiredService<IRoute66Router>();

    private List<RecordedContext> Recorded(string handlerName)
    {
        return _recorder.Contexts.Where(context => context.HandlerName == handlerName).ToList();
    }

    public sealed record MakeDinner(Guid DinnerId, FollowUp FollowUp) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    public sealed record GetDinner(Guid DinnerId) : IQuery<string>;

    public sealed record RecordedContext(string HandlerName, object? Message, string MessageId, string CorrelationId, string? CausationId);

    public sealed class ContextRecorder
    {
        private readonly ConcurrentQueue<RecordedContext> _contexts = new();

        public IReadOnlyCollection<RecordedContext> Contexts => _contexts;

        public void Record(string handlerName, IMessageContext<object?> context)
        {
            _contexts.Enqueue(new RecordedContext(handlerName, context.Message, context.MessageId, context.CorrelationId, context.CausationId));
        }

        public void Record(string handlerName, IQueryContext<object?> context)
        {
            _contexts.Enqueue(new RecordedContext(handlerName, context.Query, context.MessageId, context.CorrelationId, context.CausationId));
        }
    }

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        private readonly ContextRecorder _recorder;
        private readonly IEventRouter _eventRouter;

        public MakeDinnerHandler(ContextRecorder recorder, IEventRouter eventRouter)
        {
            _recorder = recorder;
            _eventRouter = eventRouter;
        }

        public async Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            _recorder.Record(nameof(MakeDinnerHandler), context);
            var dinnerIsReady = new DinnerIsReady(context.Message.DinnerId);

            switch (context.Message.FollowUp)
            {
                case FollowUp.PublishThroughContext:
                    await context.PublishAsync(dinnerIsReady, cancellationToken);
                    break;
                case FollowUp.PublishThroughInjectedRouter:
                    await _eventRouter.PublishAsync(dinnerIsReady, cancellationToken);
                    break;
                case FollowUp.QueryThroughContext:
                    await context.QueryAsync<GetDinner, string>(new GetDinner(context.Message.DinnerId), cancellationToken);
                    break;
            }
        }
    }

    public sealed class DinnerIsReadyAuditHandler : IEventHandler<DinnerIsReady>
    {
        private readonly ContextRecorder _recorder;

        public DinnerIsReadyAuditHandler(ContextRecorder recorder)
        {
            _recorder = recorder;
        }

        public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken = default)
        {
            _recorder.Record(nameof(DinnerIsReadyAuditHandler), context);
            return Task.CompletedTask;
        }
    }

    public sealed class DinnerIsReadyProjectionHandler : IEventHandler<DinnerIsReady>
    {
        private readonly ContextRecorder _recorder;

        public DinnerIsReadyProjectionHandler(ContextRecorder recorder)
        {
            _recorder = recorder;
        }

        public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken = default)
        {
            _recorder.Record(nameof(DinnerIsReadyProjectionHandler), context);
            return Task.CompletedTask;
        }
    }

    public sealed class GetDinnerHandler : IQueryHandler<GetDinner, string>
    {
        private readonly ContextRecorder _recorder;

        public GetDinnerHandler(ContextRecorder recorder)
        {
            _recorder = recorder;
        }

        public Task<string> HandleAsync(IQueryContext<GetDinner> context, CancellationToken cancellationToken = default)
        {
            _recorder.Record(nameof(GetDinnerHandler), context);
            return Task.FromResult("in-process");
        }
    }
}
