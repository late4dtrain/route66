using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

public class RabbitMqEntityCreationFixture
{
    // Well-formed, but never connected to: these tests only look at what EnsureCreated() registers.
    private const string ConnectionString = "amqp://guest:guest@localhost:5672/";

    private readonly ServiceCollection _services = new();
    private ServiceProvider? _serviceProvider;

    public void GivenAnApplicationThatCallsEnsureCreatedTwice()
    {
        AddApplication(builder => builder.EnsureCreated().EnsureCreated());
    }

    public void GivenAnApplicationWithBoundToButWithoutEnsureCreated()
    {
        AddApplication(_ => { });
    }

    public void WhenTheServiceProviderIsBuilt()
    {
        _serviceProvider = _services.BuildServiceProvider();
    }

    public void ThenTheCreationShouldRunBeforeAnyOtherHostedService()
    {
        var hostedServices = _serviceProvider!.GetServices<IHostedService>().ToList();

        hostedServices.First().ShouldBeOfType<RabbitMqEntityCreationHostedService>();
        hostedServices.OfType<RabbitMqEntityCreationHostedService>().ShouldHaveSingleItem();
        hostedServices.OfType<RabbitMqReceiveHostedService>().ShouldHaveSingleItem();
    }

    public void ThenEveryQueueSentToOrReceivedFromShouldBeDeclared()
    {
        Entities.QueueNames.ShouldBe(new[]
        {
            "make-dinner", "charge-card", "kitchen-dinner-events", "kitchen-table-events", "kitchen-menu-events", "kitchen-oven-events"
        }, ignoreOrder: true);
    }

    public void ThenEveryExchangePublishedOrBoundToShouldBeDeclared()
    {
        Entities.ExchangeNames.ShouldBe(new[] { "dinner-events", "table-events", "menu-events" }, ignoreOrder: true);
    }

    public void ThenEventQueuesShouldBeBoundByBoundToOrElseByThePublishingRoute()
    {
        Entities.Bindings.ShouldBe(new[]
        {
            ("kitchen-dinner-events", "dinner-events", "dinner.ready"),
            ("kitchen-table-events", "table-events", "#"),
            ("kitchen-menu-events", "menu-events", "menu.changed"),
            ("kitchen-menu-events", "menu-events", "menu.withdrawn")
        }, ignoreOrder: true);
    }

    public void ThenOnlyTheEventQueueWithNothingToBindToShouldBeUnbound()
    {
        Entities.UnboundEventQueueNames.ShouldBe(new[] { "kitchen-oven-events" });
    }

    public void ThenNoCreationShouldBeRegistered()
    {
        _serviceProvider!.GetServices<IHostedService>().OfType<RabbitMqEntityCreationHostedService>().ShouldBeEmpty();
        _serviceProvider!.GetServices<RabbitMqEntities>().ShouldBeEmpty();
    }

    private RabbitMqEntities Entities => _serviceProvider!.GetServices<RabbitMqEntities>().ShouldHaveSingleItem();

    private void AddApplication(Action<Route66RabbitMqBuilder> configureBuilder)
    {
        _services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        _services.AddRoute66(route66Options =>
        {
            configureBuilder(route66Options.UseRabbitMq(ConnectionString, rabbitMq =>
            {
                rabbitMq.Send<MakeDinner>().To("make-dinner");
                rabbitMq.Receive<MakeDinner>().From("make-dinner");
                rabbitMq.Send<ChargeCard>().To("charge-card");

                // Published here, so bound with the publishing route's exchange and routing key.
                rabbitMq.Publish<DinnerIsReady>().To("dinner-events", "dinner.ready");
                rabbitMq.Receive<DinnerIsReady>().From("kitchen-dinner-events");

                // Published by another application.
                rabbitMq.Receive<TableBooked>().From("kitchen-table-events").BoundTo("table-events");

                // Published here too, but BoundTo says how to bind it.
                rabbitMq.Publish<MenuChanged>().To("menu-events", "menu.changed");
                rabbitMq.Receive<MenuChanged>().From("kitchen-menu-events")
                    .BoundTo("menu-events", "menu.changed")
                    .BoundTo("menu-events", "menu.withdrawn");

                // Nothing says where it's published.
                rabbitMq.Receive<OvenIsHot>().From("kitchen-oven-events");
            }));
        });
    }

    public sealed record MakeDinner(Guid DinnerId) : ICommand;

    public sealed record ChargeCard(Guid DinnerId) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    public sealed record TableBooked(Guid TableId) : IEvent;

    public sealed record MenuChanged(Guid MenuId) : IEvent;

    public sealed record OvenIsHot(Guid OvenId) : IEvent;

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        public Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}
