using System.Reflection;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.InProcess.Tests.Scanning;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.InProcess.Tests.Fixtures;

public class InProcessAssemblyScanFixture
{
    private static readonly Assembly ScannedAssembly = typeof(ScanTargets).Assembly;

    private readonly RecordingCommandTransport _otherCommandTransport = new();
    private readonly RecordingEventTransport _otherEventTransport = new();
    private IServiceCollection _services = new ServiceCollection();
    private ServiceProvider? _serviceProvider;
    private Action? _configureAction;
    private ScanTargets.LocalCommand? _localCommand;
    private ScanTargets.LocalQuery? _localQuery;
    private ScanTargets.LocalEvent? _localEvent;
    private ScanTargets.RemoteCommand? _remoteCommand;
    private ScanTargets.RemoteEvent? _remoteEvent;
    private string? _queryResult;

    public void GivenTheScannedAssemblyIsRegisteredForInProcess()
    {
        _services = CreateServicesWithLocalHandlers();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFromAssembly(ScannedAssembly);
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
    }

    // Before scanning by handler type, this threw: the scan routed RemoteCommand and RemoteEvent in-process too.
    public void GivenTheScannedAssemblyIsRegisteredAlongsideAnotherTransportForTheRemoteMessages()
    {
        _services = CreateServicesWithLocalHandlers();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFromAssembly(ScannedAssembly);
            });

            route66Options.AddCommandRoute(typeof(ScanTargets.RemoteCommand), _ => _otherCommandTransport);
            route66Options.AddEventRoute(typeof(ScanTargets.RemoteEvent), _ => _otherEventTransport);
        });

        _serviceProvider = _services.BuildServiceProvider();
    }

    public void GivenTheLocalCommandHandlerIsMissingFromTheContainer()
    {
        _services = new ServiceCollection();
        _services.AddSingleton<ScanTargets.HandledMessages>();
        _services.AddTransient<IQueryHandler<ScanTargets.LocalQuery, string>, ScanTargets.LocalQueryHandler>();
        _services.AddTransient<IEventHandler<ScanTargets.LocalEvent>, ScanTargets.LocalEventHandler>();

        _configureAction = () =>
            _services.AddRoute66(route66Options =>
            {
                route66Options.UseInProcess(inProcessOptions =>
                {
                    inProcessOptions.RegisterHandlersFromAssembly(ScannedAssembly);
                });
            });
    }

    public void WhenDispatchingEachLocalMessage()
    {
        var router = _serviceProvider!.GetRequiredService<IRoute66Router>();

        _localCommand = new ScanTargets.LocalCommand(Guid.NewGuid());
        _localQuery = new ScanTargets.LocalQuery(Guid.NewGuid());
        _localEvent = new ScanTargets.LocalEvent(Guid.NewGuid());

        router.SendAsync(_localCommand).GetAwaiter().GetResult();
        _queryResult = router.QueryAsync<ScanTargets.LocalQuery, string>(_localQuery).GetAwaiter().GetResult();
        router.PublishAsync(_localEvent).GetAwaiter().GetResult();
    }

    public void WhenDispatchingEachRemoteMessage()
    {
        var router = _serviceProvider!.GetRequiredService<IRoute66Router>();

        _remoteCommand = new ScanTargets.RemoteCommand(Guid.NewGuid());
        _remoteEvent = new ScanTargets.RemoteEvent(Guid.NewGuid());

        router.SendAsync(_remoteCommand).GetAwaiter().GetResult();
        router.PublishAsync(_remoteEvent).GetAwaiter().GetResult();
    }

    public void WhenConfiguringInProcessWithTheScannedAssembly()
    {
        // Intentionally empty. Assertion is in Then.
    }

    public void ThenEachLocalMessageShouldReachItsHandler()
    {
        var handledMessages = _serviceProvider!.GetRequiredService<ScanTargets.HandledMessages>();

        handledMessages.Messages.Should().Equal(_localCommand!, _localQuery!, _localEvent!);
        _queryResult.Should().Be("local");
    }

    public void ThenEachRemoteMessageShouldReachTheOtherTransport()
    {
        _otherCommandTransport.SentMessages.Should().ContainSingle().Which.Should().BeSameAs(_remoteCommand);
        _otherEventTransport.PublishedMessages.Should().ContainSingle().Which.Should().BeSameAs(_remoteEvent);
    }

    public void ThenConfigurationShouldFailWithNoCommandHandlerError()
    {
        _configureAction.Should().NotBeNull();

        _configureAction!
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("No command handler registered for command type*LocalCommand");
    }

    private static IServiceCollection CreateServicesWithLocalHandlers()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ScanTargets.HandledMessages>();
        services.AddTransient<ICommandHandler<ScanTargets.LocalCommand>, ScanTargets.LocalCommandHandler>();
        services.AddTransient<IQueryHandler<ScanTargets.LocalQuery, string>, ScanTargets.LocalQueryHandler>();
        services.AddTransient<IEventHandler<ScanTargets.LocalEvent>, ScanTargets.LocalEventHandler>();

        return services;
    }

    public sealed class RecordingCommandTransport : ICommandTransport
    {
        public List<object> SentMessages { get; } = new();

        public Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default) where TCommand : ICommand
        {
            SentMessages.Add(message);
            return Task.CompletedTask;
        }

        public Task<ScheduledMessage> ScheduleSendAsync<TCommand>(TCommand message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where TCommand : ICommand
        {
            SentMessages.Add(message);
            return Task.FromResult(new ScheduledMessage(Guid.NewGuid().ToString(), deliverAt));
        }

        public Task<bool> CancelScheduledSendAsync<TCommand>(string scheduledMessageId, CancellationToken cancellationToken = default) where TCommand : ICommand
        {
            return Task.FromResult(false);
        }
    }

    public sealed class RecordingEventTransport : IEventTransport
    {
        public List<object> PublishedMessages { get; } = new();

        public Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
        {
            PublishedMessages.Add(message);
            return Task.CompletedTask;
        }

        public Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where TEvent : IEvent
        {
            PublishedMessages.Add(message);
            return Task.FromResult(new ScheduledMessage(Guid.NewGuid().ToString(), deliverAt));
        }

        public Task<bool> CancelScheduledPublishAsync<TEvent>(string scheduledMessageId, CancellationToken cancellationToken = default) where TEvent : IEvent
        {
            return Task.FromResult(false);
        }
    }
}
