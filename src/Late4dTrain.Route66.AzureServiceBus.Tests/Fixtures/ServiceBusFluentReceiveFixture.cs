using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using static Late4dTrain.Route66.AzureServiceBus.Tests.ServiceBusFluentReceiveTests;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

public sealed class ServiceBusFluentReceiveFixture
{
    private readonly ServiceCollection _services = new();
    private string _queue = null!;
    private string _topic = null!;
    private string _subscription = null!;
    private string _emulator = null!;
    private IConfiguration _configuration = null!;
    private Exception? _error;

    public void GivenAnOrderQueue(string queue) => _queue = queue;

    public void WhenUsingARetainedBuilder(bool configured, bool complete) =>
        _error = Record.Exception(() => _services.AddRoute66(routes =>
        {
            ServiceBusReceiveRouteBuilder retained = null!;
            void Configure(Route66AzureServiceBusOptions options)
            {
                retained = options.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>();
                if (complete)
                {
                    retained.From(_queue);
                }
            }

            if (configured)
            {
                var section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionString"] = ConnectionString
                }).Build();
                routes.UseAzureServiceBus(section, Configure);
            }
            else
            {
                routes.UseAzureServiceBus(ConnectionString, Configure);
            }
            retained.From(_queue + "-late");
        }));

    public void ThenTheIncompleteDeclarationIsRejected()
    {
        var message = _error.ShouldBeOfType<InvalidOperationException>().Message;
        message.ShouldContain(nameof(PlaceOrder));
        message.ShouldContain("From");
        _services.ShouldNotContain(d => d.ServiceType == typeof(ICommandHandler<PlaceOrder>));
    }

    public void ThenOneReceiverAndHandlerAreRegistered()
    {
        _error.ShouldBeNull();
        CheckRegistration<ICommandHandler<PlaceOrder>, PlaceOrderHandler>();
        _services.Count(d => d.ServiceType == typeof(ServiceBusReceiveLoop)).ShouldBe(1);
        _services.Count(d => d.ServiceType == typeof(IHostedService)).ShouldBe(1);
    }

    public void GivenAnOrderSubscription(Guid id)
    {
        _topic = $"events-{id:N}";
        _subscription = $"kitchen-{id:N}";
    }

    public void GivenASendRouteForTheConfiguredOrderName(string queue)
    {
        _queue = queue;
        _configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Route66:MessageTypePrefix"] = "test",
            ["Route66:AzureServiceBus:ConnectionString"] = ConnectionString,
            ["Route66:AzureServiceBus:Send:0:MessageType"] = "test.place_order",
            ["Route66:AzureServiceBus:Send:0:Queue"] = queue
        }).Build().GetSection("Route66");
    }

    public void GivenAnotherOrderHandlerIsRegistered() =>
        _services.AddTransient<ICommandHandler<PlaceOrder>, OtherPlaceOrderHandler>();

    public void GivenAnOrderReceiver(string queue)
    {
        _queue = queue;
        RegisterOrderReceiver();
    }

    public void GivenReceiversOnTheDefaultAndAlternateEmulatorPorts(string queue)
    {
        _queue = queue;
        _emulator = ConnectionString.TrimEnd(';') + ";UseDevelopmentEmulator=true";
        _services.AddRoute66(routes =>
        {
            routes.UseAzureServiceBus(_emulator, bus => bus.Receive<OrderPlaced>().From(queue));
            routes.UseAzureServiceBus(_emulator.Replace(".net/", ".net:5673/"), bus => bus.Receive<OrderPlaced>().From(queue));
        });
    }

    public void GivenAReceiverWithAnInvalidConnection(string queue) =>
        _services.AddRoute66(routes => routes.UseAzureServiceBus("placeholder", bus => bus.Receive<OrderPlaced>().From(queue)));

    public void WhenRegisteringCommandQueryAndEventHandlers()
    {
        _services.AddRoute66(routes => routes.UseAzureServiceBus(ConnectionString, bus =>
        {
            bus.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>().From(_queue);
            bus.Receive<FindOrder>().WithHandler<FindOrderHandler>().From("queries");
            bus.Receive<OrderPlaced>().WithHandler<OrderPlacedHandler>().From("events", "kitchen");
        }));
    }

    public void WhenDeclaringTheOrderReceiverAlongsideConfiguration() =>
        _services.AddRoute66(_configuration, routes => routes.UseAzureServiceBus(bus =>
            bus.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>().From(_queue)));

    public void WhenRegisteringTheOrderReceiver() => _error = Record.Exception(RegisterOrderReceiver);

    public void WhenReceivingAnotherTypeFromTheUppercaseQueueName() =>
        _error = Record.Exception(() => _services.AddRoute66(routes =>
            routes.UseAzureServiceBus(ConnectionString, bus => bus.Receive<OrderPlaced>().From(_queue.ToUpperInvariant()))));

    public void WhenReceivingFromTheSameNamespaceWithAnEntityPath()
    {
        var sameNamespace = ConnectionString.TrimEnd(';') + $";EntityPath={_queue}";
        _error = Record.Exception(() => _services.AddRoute66(routes =>
            routes.UseAzureServiceBus(sameNamespace, bus => bus.Receive<OrderPlaced>().From(_queue))));
    }

    public void WhenRegisteringTheExplicitDefaultPort() =>
        _error = Record.Exception(() => _services.AddRoute66(routes =>
            routes.UseAzureServiceBus(_emulator.Replace(".net/", ".net:5672/"), bus => bus.Receive<OrderCancelled>().From(_queue))));

    public void WhenResolvingTheReceiveLoop()
    {
        using var provider = _services.BuildServiceProvider();
        _error = Record.Exception(() => provider.GetRequiredService<ServiceBusReceiveLoop>());
    }

    public void WhenSplittingTheSubscriptionAcrossServiceBusCalls()
    {
        _error = Record.Exception(() => _services.AddRoute66(routes =>
        {
            routes.UseAzureServiceBus(ConnectionString, bus => bus.Receive<OrderPlaced>().From(_topic, _subscription));
            routes.UseAzureServiceBus(ConnectionString, bus => bus.Receive<OrderCancelled>().From(_topic, _subscription));
        }));
    }

    public void WhenGroupingOrderEventsAcrossSubscriptionsAndNamespaces()
    {
        _services.AddRoute66(routes =>
        {
            routes.UseAzureServiceBus(ConnectionString, bus =>
            {
                bus.Receive<OrderPlaced>().From(_topic, _subscription);
                bus.Receive<OrderCancelled>().From(_topic, _subscription.ToUpperInvariant());
            });
            routes.UseAzureServiceBus(ConnectionString, bus => bus.Receive<OrderPlaced>().From(_topic, "billing"));
            routes.UseAzureServiceBus(ConnectionString.Replace("route66-tests.", "other-tests."), bus =>
                bus.Receive<OrderPlaced>().From(_topic, _subscription));
        });
    }

    public void ThenAllThreeHandlersShouldBeTransient()
    {
        ThenTheOrderCommandHandlerShouldBeTransient();
        CheckRegistration<IQueryHandler<FindOrder, int>, FindOrderHandler>();
        CheckRegistration<IEventHandler<OrderPlaced>, OrderPlacedHandler>();
    }

    public void ThenTheOrderCommandHandlerShouldBeTransient() =>
        CheckRegistration<ICommandHandler<PlaceOrder>, PlaceOrderHandler>();

    public void ThenRegistrationShouldRejectMultipleCommandHandlers() =>
        _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("Multiple command handlers", Case.Sensitive);

    public void ThenRegistrationShouldNameTheDuplicateQueue()
    {
        ThenRegistrationShouldRequireOneServiceBusCall();
        _error!.Message.ShouldContain(_queue.ToUpperInvariant(), Case.Sensitive);
    }

    public void ThenRegistrationShouldRequireOneServiceBusCall() =>
        _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("one UseAzureServiceBus call", Case.Sensitive);

    public void ThenRegistrationShouldNameTheTopicAndSubscription()
    {
        var message = _error.ShouldBeOfType<InvalidOperationException>().Message;
        message.ShouldContain(_topic, Case.Sensitive);
        message.ShouldContain(_subscription, Case.Sensitive);
    }

    public void ThenTheFailureShouldOmitTheConnectionString() =>
        _error!.Message.Contains(ConnectionString, StringComparison.Ordinal).ShouldBeFalse();

    public void ThenResolutionShouldFailWithAFormatError() => _error.ShouldBeOfType<FormatException>();

    public void ThenThereShouldBeThreeReceiveLoops() =>
        _services.Count(descriptor => descriptor.ServiceType == typeof(ServiceBusReceiveLoop)).ShouldBe(3);

    private void RegisterOrderReceiver() =>
        _services.AddRoute66(routes => routes.UseAzureServiceBus(ConnectionString, bus =>
            bus.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>().From(_queue)));

    private void CheckRegistration<TService, TImplementation>()
    {
        var registration = _services.Where(d => d.ServiceType == typeof(TService)).ShouldHaveSingleItem();
        registration.ImplementationType.ShouldBe(typeof(TImplementation));
        registration.Lifetime.ShouldBe(ServiceLifetime.Transient);
    }
}
