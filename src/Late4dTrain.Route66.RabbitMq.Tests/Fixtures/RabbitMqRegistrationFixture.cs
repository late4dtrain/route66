using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

public class RabbitMqRegistrationFixture
{
    // Well-formed but unreachable. Connections open on the first send, so none of these tests reach the network.
    private const string ConnectionString = "amqp://route66:route66@route66-tests.invalid:5672/";

    private IServiceCollection _services = new ServiceCollection();
    private ServiceProvider? _serviceProvider;
    private int _configureCallCount;
    private Func<Task>? _dispatchAction;

    public void GivenMakeDinnerIsSentToAQueueAndDinnerIsReadyIsPublishedToAnExchange()
    {
        _services = new ServiceCollection();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseRabbitMq(ConnectionString, rabbitMqOptions =>
            {
                _configureCallCount++;
                rabbitMqOptions.Send<MakeDinner>().To("make-dinner");
                rabbitMqOptions.Publish<DinnerIsReady>().To("dinner-events", "dinner.ready");
            });
        });
    }

    public void GivenTwoEventsWithTheSameClassNameArePublishedUnderAMessageTypePrefix()
    {
        _services = new ServiceCollection();

        _services.AddRoute66(route66Options =>
        {
            route66Options.MessageTypePrefix = "com.late4dtrain";
            route66Options.UseRabbitMq(ConnectionString, rabbitMqOptions =>
            {
                rabbitMqOptions.Publish<Orders.Created>().To("order-events");
                rabbitMqOptions.Publish<Invoices.Created>().To("invoice-events");
            });
        });
    }

    public void GivenOneEventIsPublishedToRabbitMqAndOneWithTheSameClassNameInProcess()
    {
        _services = new ServiceCollection();

        _services.AddRoute66(route66Options =>
        {
            route66Options.MessageTypePrefix = "com.late4dtrain";
            route66Options.UseInProcess(inProcessOptions => inProcessOptions.RegisterHandlersFor<Orders.Created>());
            route66Options.UseRabbitMq(ConnectionString, rabbitMqOptions =>
            {
                rabbitMqOptions.Publish<Invoices.Created>().To("invoice-events");
            });
        });
    }

    public void WhenBuildingTheServiceProvider()
    {
        _serviceProvider = _services.BuildServiceProvider();
    }

    public void WhenSendingCancelDinnerCommand()
    {
        _serviceProvider = _services.BuildServiceProvider();
        var commandRouter = _serviceProvider.GetRequiredService<ICommandRouter>();
        _dispatchAction = async () => await commandRouter.SendAsync(new CancelDinner(Guid.NewGuid()));
    }

    public void WhenPublishingDinnerCancelledEvent()
    {
        _serviceProvider = _services.BuildServiceProvider();
        var eventRouter = _serviceProvider.GetRequiredService<IEventRouter>();
        _dispatchAction = async () => await eventRouter.PublishAsync(new DinnerCancelled(Guid.NewGuid()));
    }

    public void ThenTheConfigureCallbackShouldHaveRunOnce()
    {
        _configureCallCount.Should().Be(1);
    }

    public void ThenCommandsAndEventsShouldShareOneRouter()
    {
        var serviceProvider = _serviceProvider!;
        var commandRouter = serviceProvider.GetRequiredService<ICommandRouter>();
        var eventRouter = serviceProvider.GetRequiredService<IEventRouter>();

        eventRouter.Should().BeSameAs(commandRouter);
    }

    public void ThenBuildingTheRouterShouldFailBecauseBothEventsAreNamedTheSame()
    {
        var serviceProvider = _serviceProvider!;
        var resolveRouter = () => serviceProvider.GetRequiredService<IEventRouter>();

        resolveRouter.Should().Throw<InvalidOperationException>()
            .WithMessage("Message types *Orders+Created and *Invoices+Created are both named \"com.late4dtrain.created\"*");
    }

    public void ThenTheRouterShouldBuild()
    {
        var serviceProvider = _serviceProvider!;
        var resolveRouter = () => serviceProvider.GetRequiredService<IEventRouter>();

        resolveRouter.Should().NotThrow();
    }

    public void ThenSendingShouldFailWithRouteNotFound()
    {
        _dispatchAction.Should().NotBeNull();

        _dispatchAction!
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("No route found for command type*")
            .GetAwaiter()
            .GetResult();
    }

    public void ThenPublishingShouldFailWithRouteNotFound()
    {
        _dispatchAction.Should().NotBeNull();

        _dispatchAction!
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("No route found for event type*")
            .GetAwaiter()
            .GetResult();
    }

    public sealed record MakeDinner(Guid DinnerId) : ICommand
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record CancelDinner(Guid DinnerId) : ICommand
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record DinnerCancelled(Guid DinnerId) : IEvent
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public static class Orders
    {
        public sealed record Created(Guid OrderId) : IEvent
        {
            public Guid CorrelationId { get; set; } = Guid.NewGuid();
        }
    }

    public static class Invoices
    {
        public sealed record Created(Guid InvoiceId) : IEvent
        {
            public Guid CorrelationId { get; set; } = Guid.NewGuid();
        }
    }
}
