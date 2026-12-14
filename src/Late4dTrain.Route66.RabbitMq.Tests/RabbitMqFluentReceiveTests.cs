using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqFluentReceiveTests
{
    private const string ConnectionString = "amqp://guest:guest@localhost:5672/";

    [Fact]
    public void Receive_RegistersTransientHandlersAndPreservesQueueBinding()
    {
        var services = new ServiceCollection();
        services.AddRoute66(route66 => route66.UseRabbitMq(ConnectionString, rabbitMq =>
        {
            rabbitMq.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>().From("orders");
            rabbitMq.Receive<FindOrder>().WithHandler<FindOrderHandler>().From("queries");
            rabbitMq.Receive<OrderPlaced>().WithHandler<OrderPlacedHandler>()
                .From("kitchen-events").BoundTo("order-events", "placed");
        }));

        AssertRegistration<ICommandHandler<PlaceOrder>, PlaceOrderHandler>(services);
        AssertRegistration<IQueryHandler<FindOrder, int>, FindOrderHandler>(services);
        AssertRegistration<IEventHandler<OrderPlaced>, OrderPlacedHandler>(services);
    }

    [Fact]
    public void Receive_RepeatedPairAcrossAddRoute66CallsAddsOneService()
    {
        var services = new ServiceCollection();
        services.AddRoute66(route66 => route66.UseRabbitMq(ConnectionString, rabbitMq =>
            rabbitMq.Receive<OrderPlaced>().WithHandler<OrderPlacedHandler>().From("first")));
        services.AddRoute66(route66 => route66.UseRabbitMq(ConnectionString, rabbitMq =>
            rabbitMq.Receive<OrderPlaced>().WithHandler<OrderPlacedHandler>().From("second")));

        AssertRegistration<IEventHandler<OrderPlaced>, OrderPlacedHandler>(services);
    }

    [Fact]
    public void Receive_SplittingAQueueAcrossAddRoute66CallsFailsAtRegistration()
    {
        var services = new ServiceCollection();
        services.AddRoute66(route66 => route66.UseRabbitMq(ConnectionString, rabbitMq =>
            rabbitMq.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>().From("orders")));

        var exception = Assert.Throws<InvalidOperationException>(() => services.AddRoute66(route66 =>
            route66.UseRabbitMq(ConnectionString, rabbitMq => rabbitMq.Receive<OrderPlaced>().From("orders"))));

        Assert.Contains("orders", exception.Message);
        Assert.Contains("one UseRabbitMq call", exception.Message);
        Assert.DoesNotContain(ConnectionString, exception.Message);
    }

    [Fact]
    public void Receive_ChangingCredentialsOrSpellingTheDefaultVirtualHostDoesNotCreateAnotherQueue()
    {
        var services = new ServiceCollection();
        services.AddRoute66(route66 => route66.UseRabbitMq(ConnectionString, rabbitMq =>
            rabbitMq.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>().From("orders")));
        var sameBroker = new UriBuilder(ConnectionString) { UserName = "", Password = "", Port = -1, Path = "/%2F" };

        var exception = Assert.Throws<InvalidOperationException>(() => services.AddRoute66(route66 =>
            route66.UseRabbitMq(sameBroker.Uri.AbsoluteUri, rabbitMq => rabbitMq.Receive<OrderPlaced>().From("orders"))));

        Assert.Contains("one UseRabbitMq call", exception.Message);
        Assert.DoesNotContain(ConnectionString, exception.Message);
        Assert.DoesNotContain(sameBroker.Uri.AbsoluteUri, exception.Message);
    }

    [Fact]
    public void Receive_GroupsTypesWithinOneCallAndAllowsTheSameQueueOnAnotherBroker()
    {
        var services = new ServiceCollection();
        services.AddRoute66(route66 =>
        {
            route66.UseRabbitMq(ConnectionString, rabbitMq =>
            {
                rabbitMq.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>().From("orders");
                rabbitMq.Receive<OrderPlaced>().From("orders");
            });
            route66.UseRabbitMq(ConnectionString.Replace("localhost", "other.invalid"), rabbitMq =>
                rabbitMq.Receive<OrderPlaced>().From("orders"));
        });

        Assert.Equal(2, services.Count(descriptor => descriptor.ServiceType == typeof(RabbitMqReceiveLoop)));
    }

    [Fact]
    public void Receive_KeepsVirtualHostsPortsAndCaseSensitiveQueueNamesSeparate()
    {
        var services = new ServiceCollection();
        services.AddRoute66(route66 =>
        {
            route66.UseRabbitMq(ConnectionString, rabbitMq => rabbitMq.Receive<OrderPlaced>().From("orders"));
            route66.UseRabbitMq(ConnectionString, rabbitMq => rabbitMq.Receive<OrderPlaced>().From("ORDERS"));
            route66.UseRabbitMq(ConnectionString + "other", rabbitMq => rabbitMq.Receive<OrderPlaced>().From("orders"));
            route66.UseRabbitMq(new UriBuilder(ConnectionString) { Port = 5673 }.Uri.AbsoluteUri, rabbitMq =>
                rabbitMq.Receive<OrderPlaced>().From("orders"));
        });

        Assert.Equal(4, services.Count(descriptor => descriptor.ServiceType == typeof(RabbitMqReceiveLoop)));
    }

    [Fact]
    public void Receive_InvalidConnectionIsStillValidatedWhenResolvingTheLoop()
    {
        var services = new ServiceCollection();
        services.AddRoute66(route66 => route66.UseRabbitMq("placeholder", rabbitMq =>
            rabbitMq.Receive<OrderPlaced>().From("orders")));

        using var provider = services.BuildServiceProvider();
        Assert.Throws<UriFormatException>(() => provider.GetRequiredService<RabbitMqReceiveLoop>());
    }

    [Fact]
    public void Receive_UnfinishedHandlerDeclarationFails()
    {
        var services = new ServiceCollection();
        var exception = Assert.Throws<InvalidOperationException>(() => services.AddRoute66(route66 =>
            route66.UseRabbitMq(ConnectionString, rabbitMq =>
                rabbitMq.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>())));

        Assert.Contains("needs a source", exception.Message);
    }

    private static void AssertRegistration<TService, TImplementation>(IServiceCollection services)
    {
        var registration = Assert.Single(services, descriptor => descriptor.ServiceType == typeof(TService));
        Assert.Equal(typeof(TImplementation), registration.ImplementationType);
        Assert.Equal(ServiceLifetime.Transient, registration.Lifetime);
    }

    public sealed record PlaceOrder : ICommand;
    public sealed record FindOrder : IQuery<int>;
    public sealed record OrderPlaced : IEvent;

    public sealed class PlaceOrderHandler : ICommandHandler<PlaceOrder>
    {
        public Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    public sealed class FindOrderHandler : IQueryHandler<FindOrder, int>
    {
        public Task<int> HandleAsync(IQueryContext<FindOrder> context, CancellationToken cancellationToken = default) => Task.FromResult(1);
    }

    public sealed class OrderPlacedHandler : IEventHandler<OrderPlaced>
    {
        public Task HandleAsync(IMessageContext<OrderPlaced> context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
