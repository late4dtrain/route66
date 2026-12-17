using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Late4dTrain.Route66.Direct.Tests.Fixtures;

public class DirectEventRegistrationFixture
{
    private IServiceCollection _services = new ServiceCollection();
    private ServiceProvider? _serviceProvider;
    private IEventRouter? _eventRouter;
    private DinnerCreated? _dinnerCreated;
    private Func<Task>? _eventAction;

    public void GivenSingleDinnerCreatedHandlerIsRegisteredForDirect()
    {
        _services = new ServiceCollection();
        _services.AddSingleton<EventInvocationRecorder>();
        _services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedAuditHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseDirect(directOptions =>
            {
                directOptions.Publish<DinnerCreated>();
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
        _eventRouter = _serviceProvider.GetRequiredService<IEventRouter>();
    }

    public void GivenMultipleDinnerCreatedHandlersAreRegisteredForDirect()
    {
        _services = new ServiceCollection();
        _services.AddSingleton<EventInvocationRecorder>();
        _services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedAuditHandler>();
        _services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedProjectionHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseDirect(directOptions =>
            {
                directOptions.Publish<DinnerCreated>();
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
            route66Options.UseDirect(directOptions =>
            {
                directOptions.Publish<DinnerCreated>();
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
            route66Options.UseDirect(directOptions =>
            {
                directOptions.Publish<DinnerCreated>();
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
            route66Options.UseDirect(directOptions =>
            {
                directOptions.Publish<DinnerCreated>();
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

        recorder.HandlerNames.ShouldHaveSingleItem().ShouldBe(nameof(DinnerCreatedAuditHandler));
        recorder.LastEvent.ShouldBeSameAs(_dinnerCreated);
    }

    public void ThenAllHandlersShouldBeInvokedWithThePublishedEvent()
    {
        var recorder = _serviceProvider!.GetRequiredService<EventInvocationRecorder>();

        recorder.HandlerNames.Count().ShouldBe(2);
        recorder.HandlerNames.ShouldContain(nameof(DinnerCreatedAuditHandler));
        recorder.HandlerNames.ShouldContain(nameof(DinnerCreatedProjectionHandler));
        recorder.LastEvent.ShouldBeSameAs(_dinnerCreated);
    }

    public void ThenPublishingShouldFailWithRouteNotFound()
    {
        _eventAction.ShouldNotBeNull();

        _eventAction!
            .ShouldThrowAsync<InvalidOperationException>().GetAwaiter().GetResult().Message.ShouldStartWith("No route found for event type");
    }

    public void ThenPublishingShouldCompleteWithoutThrowing()
    {
        _eventAction.ShouldNotBeNull();

        _eventAction!
            .ShouldNotThrowAsync()
            .GetAwaiter()
            .GetResult();
    }

    public sealed record DinnerCreated(Guid DinnerId) : IEvent;

    public sealed record DinnerCancelled(Guid DinnerId) : IEvent;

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

        public Task HandleAsync(IMessageContext<DinnerCreated> context, CancellationToken cancellationToken = default)
        {
            _recorder.Record(nameof(DinnerCreatedAuditHandler), context.Message);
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

        public Task HandleAsync(IMessageContext<DinnerCreated> context, CancellationToken cancellationToken = default)
        {
            _recorder.Record(nameof(DinnerCreatedProjectionHandler), context.Message);
            return Task.CompletedTask;
        }
    }
}
