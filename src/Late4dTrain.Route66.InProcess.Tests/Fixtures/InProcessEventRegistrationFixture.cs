using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.InProcess.Tests.Fixtures;

public class InProcessEventRegistrationFixture
{
    private IServiceCollection _services = new ServiceCollection();
    private ServiceProvider? _serviceProvider;
    private IEventRouter? _eventRouter;
    private DinnerCreated? _dinnerCreated;
    private Func<Task>? _eventAction;

    public void GivenSingleDinnerCreatedHandlerIsRegisteredForInProcess()
    {
        _services = new ServiceCollection();
        _services.AddSingleton<EventInvocationRecorder>();
        _services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedAuditHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<DinnerCreated>();
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
        _eventRouter = _serviceProvider.GetRequiredService<IEventRouter>();
    }

    public void GivenMultipleDinnerCreatedHandlersAreRegisteredForInProcess()
    {
        _services = new ServiceCollection();
        _services.AddSingleton<EventInvocationRecorder>();
        _services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedAuditHandler>();
        _services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedProjectionHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<DinnerCreated>();
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
        _eventRouter = _serviceProvider.GetRequiredService<IEventRouter>();
    }

    public void GivenDinnerCreatedIsRegisteredButDinnerCancelledIsNot()
    {
        _services = new ServiceCollection();
        _services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedAuditHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<DinnerCreated>();
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
        _eventRouter = _serviceProvider.GetRequiredService<IEventRouter>();
    }

    public void GivenDinnerCreatedIsRegisteredWithoutHandlers()
    {
        _services = new ServiceCollection();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<DinnerCreated>();
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
        _eventRouter = _serviceProvider.GetRequiredService<IEventRouter>();
    }

    public void GivenDinnerCreatedHandlerIsAddedToTheContainerAfterAddRoute66()
    {
        _services = new ServiceCollection();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<DinnerCreated>();
            });
        });

        _services.AddSingleton<EventInvocationRecorder>();
        _services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedAuditHandler>();

        _serviceProvider = _services.BuildServiceProvider();
        _eventRouter = _serviceProvider.GetRequiredService<IEventRouter>();
    }

    public void WhenPublishingDinnerCreatedEvent()
    {
        _dinnerCreated = new DinnerCreated(Guid.NewGuid());
        _eventAction = async () => await _eventRouter!.PublishAsync(_dinnerCreated);
        _eventAction().GetAwaiter().GetResult();
    }

    public void WhenPublishingDinnerCancelledEvent()
    {
        _eventAction = async () => await _eventRouter!.PublishAsync(new DinnerCancelled(Guid.NewGuid()));
    }

    public void ThenSingleHandlerShouldBeInvokedWithThePublishedEvent()
    {
        var recorder = _serviceProvider!.GetRequiredService<EventInvocationRecorder>();

        recorder.HandlerNames.Should().ContainSingle().Which.Should().Be(nameof(DinnerCreatedAuditHandler));
        recorder.LastEvent.Should().BeSameAs(_dinnerCreated);
    }

    public void ThenAllHandlersShouldBeInvokedWithThePublishedEvent()
    {
        var recorder = _serviceProvider!.GetRequiredService<EventInvocationRecorder>();

        recorder.HandlerNames.Should().HaveCount(2);
        recorder.HandlerNames.Should().Contain(nameof(DinnerCreatedAuditHandler));
        recorder.HandlerNames.Should().Contain(nameof(DinnerCreatedProjectionHandler));
        recorder.LastEvent.Should().BeSameAs(_dinnerCreated);
    }

    public void ThenPublishingShouldFailWithRouteNotFound()
    {
        _eventAction.Should().NotBeNull();

        _eventAction!
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("No route found for event type*")
            .GetAwaiter()
            .GetResult();
    }

    public void ThenPublishingShouldCompleteWithoutThrowing()
    {
        _eventAction.Should().NotBeNull();

        _eventAction!
            .Should()
            .NotThrowAsync()
            .GetAwaiter()
            .GetResult();
    }

    public sealed record DinnerCreated(Guid DinnerId) : IEvent
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record DinnerCancelled(Guid DinnerId) : IEvent
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed class EventInvocationRecorder
    {
        public IList<string> HandlerNames { get; } = new List<string>();
        public DinnerCreated? LastEvent { get; private set; }

        public void Record(string handlerName, DinnerCreated @event)
        {
            HandlerNames.Add(handlerName);
            LastEvent = @event;
        }
    }

    public sealed class DinnerCreatedAuditHandler : IEventHandler<DinnerCreated>
    {
        private readonly EventInvocationRecorder _recorder;

        public DinnerCreatedAuditHandler(EventInvocationRecorder recorder)
        {
            _recorder = recorder;
        }

        public Task HandleAsync(DinnerCreated @event, CancellationToken cancellationToken = default)
        {
            _recorder.Record(nameof(DinnerCreatedAuditHandler), @event);
            return Task.CompletedTask;
        }
    }

    public sealed class DinnerCreatedProjectionHandler : IEventHandler<DinnerCreated>
    {
        private readonly EventInvocationRecorder _recorder;

        public DinnerCreatedProjectionHandler(EventInvocationRecorder recorder)
        {
            _recorder = recorder;
        }

        public Task HandleAsync(DinnerCreated @event, CancellationToken cancellationToken = default)
        {
            _recorder.Record(nameof(DinnerCreatedProjectionHandler), @event);
            return Task.CompletedTask;
        }
    }
}
