using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.InProcess.Tests.Fixtures;

public class InProcessMessageContextFixture
{
    private ServiceProvider? _serviceProvider;
    private MessageContext? _currentAfterDispatch;

    public void GivenHandlersThatRecordTheCurrentMessageAreRegistered()
    {
        var services = new ServiceCollection();
        services.AddSingleton<CurrentMessageRecorder>();
        services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        services.AddTransient<IEventHandler<DinnerIsReady>, DinnerIsReadyAuditHandler>();
        services.AddTransient<IEventHandler<DinnerIsReady>, DinnerIsReadyProjectionHandler>();
        services.AddTransient<IQueryHandler<GetDinner, string>, GetDinnerHandler>();

        services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<MakeDinner>();
                inProcessOptions.RegisterHandlersFor<DinnerIsReady>();
                inProcessOptions.RegisterHandlersFor<GetDinner>();
            });
        });

        _serviceProvider = services.BuildServiceProvider();
    }

    public void WhenSendingMakeDinnerTwice()
    {
        var commandRouter = _serviceProvider!.GetRequiredService<ICommandRouter>();
        commandRouter.SendAsync(new MakeDinner(Guid.NewGuid())).GetAwaiter().GetResult();
        commandRouter.SendAsync(new MakeDinner(Guid.NewGuid())).GetAwaiter().GetResult();
        _currentAfterDispatch = MessageContext.Current;
    }

    public void WhenPublishingDinnerIsReady()
    {
        _serviceProvider!.GetRequiredService<IEventRouter>().PublishAsync(new DinnerIsReady(Guid.NewGuid())).GetAwaiter().GetResult();
        _currentAfterDispatch = MessageContext.Current;
    }

    public void WhenQueryingGetDinner()
    {
        _serviceProvider!.GetRequiredService<IQueryRouter>().QueryAsync<GetDinner, string>(new GetDinner(Guid.NewGuid())).GetAwaiter().GetResult();
        _currentAfterDispatch = MessageContext.Current;
    }

    public void ThenEachDispatchShouldHaveHadItsOwnMessageId()
    {
        var messageIds = Recorder.MessageIds;

        messageIds.Should().HaveCount(2).And.OnlyHaveUniqueItems();
        messageIds.Should().AllSatisfy(messageId => messageId.Should().NotBeNullOrEmpty());
    }

    public void ThenBothEventHandlersShouldHaveSeenTheSameMessageId()
    {
        var messageIds = Recorder.MessageIds;

        messageIds.Should().HaveCount(2);
        messageIds.Distinct().Should().ContainSingle().Which.Should().NotBeNullOrEmpty();
    }

    public void ThenTheQueryHandlerShouldHaveSeenAMessageId()
    {
        Recorder.MessageIds.Should().ContainSingle().Which.Should().NotBeNullOrEmpty();
    }

    public void ThenNoMessageShouldBeCurrentAfterDispatch()
    {
        _currentAfterDispatch.Should().BeNull();
    }

    private CurrentMessageRecorder Recorder => _serviceProvider!.GetRequiredService<CurrentMessageRecorder>();

    public sealed record MakeDinner(Guid DinnerId) : ICommand
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record GetDinner(Guid DinnerId) : IQuery<string>
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed class CurrentMessageRecorder
    {
        public IList<string?> MessageIds { get; } = new List<string?>();

        public void Record()
        {
            MessageIds.Add(MessageContext.Current?.MessageId);
        }
    }

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        private readonly CurrentMessageRecorder _recorder;

        public MakeDinnerHandler(CurrentMessageRecorder recorder)
        {
            _recorder = recorder;
        }

        public Task HandleAsync(MakeDinner command, CancellationToken cancellationToken = default)
        {
            _recorder.Record();
            return Task.CompletedTask;
        }
    }

    public sealed class DinnerIsReadyAuditHandler : IEventHandler<DinnerIsReady>
    {
        private readonly CurrentMessageRecorder _recorder;

        public DinnerIsReadyAuditHandler(CurrentMessageRecorder recorder)
        {
            _recorder = recorder;
        }

        public Task HandleAsync(DinnerIsReady @event, CancellationToken cancellationToken = default)
        {
            _recorder.Record();
            return Task.CompletedTask;
        }
    }

    public sealed class DinnerIsReadyProjectionHandler : IEventHandler<DinnerIsReady>
    {
        private readonly CurrentMessageRecorder _recorder;

        public DinnerIsReadyProjectionHandler(CurrentMessageRecorder recorder)
        {
            _recorder = recorder;
        }

        public Task HandleAsync(DinnerIsReady @event, CancellationToken cancellationToken = default)
        {
            _recorder.Record();
            return Task.CompletedTask;
        }
    }

    public sealed class GetDinnerHandler : IQueryHandler<GetDinner, string>
    {
        private readonly CurrentMessageRecorder _recorder;

        public GetDinnerHandler(CurrentMessageRecorder recorder)
        {
            _recorder = recorder;
        }

        public Task<string> HandleAsync(GetDinner query, CancellationToken cancellationToken = default)
        {
            _recorder.Record();
            return Task.FromResult("in-process");
        }
    }
}
