using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.InProcess.Tests;

public class InProcessEventRegistrationTests
{
    [Fact]
    public async Task PublishAsync_WhenEventIsRegistered_ResolvesAndExecutesSingleHandler()
    {
        var services = new ServiceCollection();
        services.AddSingleton<EventInvocationRecorder>();
        services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedAuditHandler>();

        services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<DinnerCreated>();
            });
        });

        using var serviceProvider = services.BuildServiceProvider();
        var eventRouter = serviceProvider.GetRequiredService<IEventRouter>();

        var @event = new DinnerCreated(Guid.NewGuid());

        await eventRouter.PublishAsync(@event);

        var recorder = serviceProvider.GetRequiredService<EventInvocationRecorder>();
        recorder.HandlerNames.Should().ContainSingle().Which.Should().Be(nameof(DinnerCreatedAuditHandler));
        recorder.LastEvent.Should().BeSameAs(@event);
    }

    [Fact]
    public async Task PublishAsync_WhenMultipleHandlersAreRegistered_ExecutesAllHandlers()
    {
        var services = new ServiceCollection();
        services.AddSingleton<EventInvocationRecorder>();
        services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedAuditHandler>();
        services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedProjectionHandler>();

        services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<DinnerCreated>();
            });
        });

        using var serviceProvider = services.BuildServiceProvider();
        var eventRouter = serviceProvider.GetRequiredService<IEventRouter>();

        var @event = new DinnerCreated(Guid.NewGuid());

        await eventRouter.PublishAsync(@event);

        var recorder = serviceProvider.GetRequiredService<EventInvocationRecorder>();
        recorder.HandlerNames.Should().HaveCount(2);
        recorder.HandlerNames.Should().Contain(nameof(DinnerCreatedAuditHandler));
        recorder.HandlerNames.Should().Contain(nameof(DinnerCreatedProjectionHandler));
        recorder.LastEvent.Should().BeSameAs(@event);
    }

    [Fact]
    public async Task PublishAsync_WhenEventIsNotRegistered_ThrowsRouteNotFound()
    {
        var services = new ServiceCollection();
        services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedAuditHandler>();

        services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<DinnerCreated>();
            });
        });

        using var serviceProvider = services.BuildServiceProvider();
        var eventRouter = serviceProvider.GetRequiredService<IEventRouter>();

        Func<Task> act = async () => await eventRouter.PublishAsync(new DinnerCancelled(Guid.NewGuid()));

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("No route found for event type*");
    }

    [Fact]
    public async Task PublishAsync_WhenEventIsRegisteredWithoutHandlers_CompletesWithoutExecutingAnyHandler()
    {
        var services = new ServiceCollection();

        services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<DinnerCreated>();
            });
        });

        using var serviceProvider = services.BuildServiceProvider();
        var eventRouter = serviceProvider.GetRequiredService<IEventRouter>();

        var @event = new DinnerCreated(Guid.NewGuid());

        Func<Task> act = async () => await eventRouter.PublishAsync(@event);

        await act.Should().NotThrowAsync();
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
