using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class ServiceBusFluentReceiveTests
{
    private const string ConnectionString =
        "Endpoint=sb://route66-tests.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=cm91dGU2Ng==";

    [Fact]
    public void Receive_RegistersTransientCommandQueryAndEventHandlers()
    {
        var services = new ServiceCollection();
        services.AddRoute66(route66 => route66.UseAzureServiceBus(ConnectionString, bus =>
        {
            bus.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>().From("orders");
            bus.Receive<FindOrder>().WithHandler<FindOrderHandler>().From("queries");
            bus.Receive<OrderPlaced>().WithHandler<OrderPlacedHandler>().From("events", "kitchen");
        }));

        AssertRegistration<ICommandHandler<PlaceOrder>, PlaceOrderHandler>(services);
        AssertRegistration<IQueryHandler<FindOrder, int>, FindOrderHandler>(services);
        AssertRegistration<IEventHandler<OrderPlaced>, OrderPlacedHandler>(services);
    }

    [Fact]
    public void Receive_RegisteredBeforeConfiguredRouteLookupNamesTheMessage()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Route66:MessageTypePrefix"] = "test",
            ["Route66:AzureServiceBus:ConnectionString"] = ConnectionString,
            ["Route66:AzureServiceBus:Send:0:MessageType"] = "test.place_order",
            ["Route66:AzureServiceBus:Send:0:Queue"] = "orders"
        }).Build().GetSection("Route66");

        var services = new ServiceCollection();
        services.AddRoute66(configuration, route66 => route66.UseAzureServiceBus(bus =>
            bus.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>().From("orders")));

        AssertRegistration<ICommandHandler<PlaceOrder>, PlaceOrderHandler>(services);
    }

    [Fact]
    public void Receive_SecondCommandImplementationStillFails()
    {
        var services = new ServiceCollection();
        services.AddTransient<ICommandHandler<PlaceOrder>, OtherPlaceOrderHandler>();

        var exception = Assert.Throws<InvalidOperationException>(() => services.AddRoute66(route66 =>
            route66.UseAzureServiceBus(ConnectionString, bus =>
                bus.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>().From("orders"))));

        Assert.Contains("Multiple command handlers", exception.Message);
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

    public sealed class OtherPlaceOrderHandler : ICommandHandler<PlaceOrder>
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
