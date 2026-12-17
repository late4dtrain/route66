using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using static Late4dTrain.Route66.RabbitMq.Tests.RabbitMqFluentReceiveTests;

namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

public sealed class RabbitMqFluentReceiveFixture
{
    private readonly ServiceCollection _services = new();
    private string _queue = null!;
    private string _broker = ConnectionString;
    private Exception? _error;

    public void GivenAnOrderQueue(string queue) => _queue = queue;

    public void GivenARequiredEvent(string queue, bool configured)
    {
        _queue = queue;
        _services.AddKeyedSingleton<IEventHandler<OrderPlaced>, OrderPlacedHandler>("other");
        _services.AddRoute66(routes =>
        {
            routes.AddMessageTypesFrom(typeof(OrderPlaced).Assembly);
            if (configured)
            {
                var section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionString"] = ConnectionString,
                    ["Receive:0:MessageType"] = typeof(OrderPlaced).FullName,
                    ["Receive:0:Queue"] = queue,
                    ["Receive:0:RequireHandler"] = "true"
                }).Build();
                routes.UseRabbitMq(section, options => options.Receive<OrderPlaced>().From("optional"));
            }
            else
            {
                routes.UseRabbitMq(ConnectionString, options =>
                {
                    options.Receive<OrderPlaced>().From("optional");
                    options.Receive<OrderPlaced>().RequireHandler().From(_queue);
                });
            }
        });
    }

    public async Task WhenStartingWithoutAnUnkeyedHandler(bool manual)
    {
        await using var provider = _services.BuildServiceProvider();
        var loops = provider.GetServices<RabbitMqReceiveLoop>().ToArray();
        loops.Length.ShouldBe(2);
        loops[0].ValidateHandlers();
        _error = await Record.ExceptionAsync(() => manual
            ? loops[1].StartAsync()
            : provider.GetRequiredService<IHostedService>().StartAsync(default));
        loops[0].Snapshot.State.ShouldBe(ReceiverState.Stopped);
    }

    public void ThenStartupShouldFailBeforeOpeningTheFirstConsumer()
    {
        var error = _error.ShouldBeOfType<RequiredHandlerUnavailableException>();
        error.Contract.ShouldBe(typeof(OrderPlaced));
        error.Message.ShouldContain(_queue, Case.Insensitive);
        error.Message.ShouldNotContain(ConnectionString);
    }

    public async Task AndALateFactoryCanPassPreflightWithoutBeingCalled()
    {
        var activations = 0;
        _services.AddScoped<IEventHandler<OrderPlaced>>(_ =>
        {
            activations++;
            return new OrderPlacedHandler();
        });
        await using var provider = _services.BuildServiceProvider();
        foreach (var loop in provider.GetServices<RabbitMqReceiveLoop>())
        {
            loop.ValidateHandlers();
        }
        activations.ShouldBe(0);
    }

    public void WhenDeclaringInvalidRequirement(string invalid) =>
        _error = Record.Exception(() => _services.AddRoute66(routes => routes.UseRabbitMq(ConnectionString, options =>
        {
            switch (invalid)
            {
                case "incomplete":
                    options.Receive<OrderPlaced>().RequireHandler();
                    break;
                case "command":
                    options.Receive<PlaceOrder>().RequireHandler();
                    break;
                case "query":
                    options.Receive<FindOrder>().RequireHandler();
                    break;
                case "conflict":
                    options.Receive<OrderPlaced>().RequireHandler().From(_queue);
                    options.Receive<OrderPlaced>().From(_queue);
                    break;
            }
        })));

    public void ThenTheRequirementShouldBeRejected() =>
        _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("RequireHandler");

    public void WhenUsingARetainedBuilder(bool configured, bool complete) =>
        _error = Record.Exception(() => _services.AddRoute66(routes =>
        {
            RabbitMqReceiveRouteBuilder retained = null!;
            void Configure(Route66RabbitMqOptions options)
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
                routes.UseRabbitMq(section, Configure);
            }
            else
            {
                routes.UseRabbitMq(ConnectionString, Configure);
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
        _services.Count(d => d.ServiceType == typeof(RabbitMqReceiveLoop)).ShouldBe(1);
        _services.Count(d => d.ServiceType == typeof(IHostedService)).ShouldBe(1);
    }

    public void GivenABroker(Guid id) =>
        _broker = new UriBuilder(ConnectionString) { Host = $"broker-{id:N}.invalid" }.Uri.AbsoluteUri;

    public void GivenAnEventReceiver(string queue)
    {
        _queue = queue;
        RegisterEventReceiver(queue);
    }

    public void GivenAnOrderReceiver(string queue)
    {
        _queue = queue;
        _services.AddRoute66(routes => routes.UseRabbitMq(ConnectionString, broker =>
            broker.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>().From(queue)));
    }

    public void GivenAReceiverWithAnInvalidConnection(string queue) =>
        _services.AddRoute66(routes => routes.UseRabbitMq("placeholder", broker => broker.Receive<OrderPlaced>().From(queue)));

    public void WhenRegisteringHandlersAndBindingTheEventQueue()
    {
        _services.AddRoute66(routes => routes.UseRabbitMq(ConnectionString, broker =>
        {
            broker.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>().From(_queue);
            broker.Receive<FindOrder>().WithHandler<FindOrderHandler>().From("queries");
            broker.Receive<OrderPlaced>().WithHandler<OrderPlacedHandler>()
                .From("kitchen-events").BoundTo("order-events", "placed");
        }));
    }

    public void WhenDeclaringTheSameHandlerOnAnotherQueue() => RegisterEventReceiver($"{_queue}-second");

    public void WhenReceivingAnotherTypeFromTheSameQueue() =>
        _error = Record.Exception(() => _services.AddRoute66(routes =>
            routes.UseRabbitMq(_broker, broker => broker.Receive<OrderPlaced>().From(_queue))));

    public void WhenReceivingUsingTheExplicitDefaultVirtualHostWithoutCredentials()
    {
        _broker = new UriBuilder(ConnectionString) { UserName = "", Password = "", Port = -1, Path = "/%2F" }.Uri.AbsoluteUri;
        WhenReceivingAnotherTypeFromTheSameQueue();
    }

    public void WhenGroupingOrdersAndReusingTheQueueOnAnotherBroker()
    {
        _services.AddRoute66(routes =>
        {
            routes.UseRabbitMq(ConnectionString, broker =>
            {
                broker.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>().From(_queue);
                broker.Receive<OrderPlaced>().From(_queue);
            });
            routes.UseRabbitMq(ConnectionString.Replace("localhost", "other.invalid"), broker =>
                broker.Receive<OrderPlaced>().From(_queue));
        });
    }

    public void WhenVaryingQueueCaseVirtualHostAndPort()
    {
        _services.AddRoute66(routes =>
        {
            routes.UseRabbitMq(ConnectionString, broker => broker.Receive<OrderPlaced>().From(_queue));
            routes.UseRabbitMq(ConnectionString, broker => broker.Receive<OrderPlaced>().From(_queue.ToUpperInvariant()));
            routes.UseRabbitMq(ConnectionString + "other", broker => broker.Receive<OrderPlaced>().From(_queue));
            routes.UseRabbitMq(new UriBuilder(ConnectionString) { Port = 5673 }.Uri.AbsoluteUri, broker =>
                broker.Receive<OrderPlaced>().From(_queue));
        });
    }

    public void WhenResolvingTheReceiveLoop()
    {
        using var provider = _services.BuildServiceProvider();
        _error = Record.Exception(() => provider.GetRequiredService<RabbitMqReceiveLoop>());
    }

    public void WhenDeclaringAnOrderHandlerWithoutASource() =>
        _error = Record.Exception(() => _services.AddRoute66(routes =>
            routes.UseRabbitMq(_broker, broker => broker.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>())));

    public void ThenAllThreeHandlersShouldBeTransient()
    {
        CheckRegistration<ICommandHandler<PlaceOrder>, PlaceOrderHandler>();
        CheckRegistration<IQueryHandler<FindOrder, int>, FindOrderHandler>();
        ThenThereShouldBeOneTransientEventHandler();
    }

    public void ThenThereShouldBeOneTransientEventHandler() =>
        CheckRegistration<IEventHandler<OrderPlaced>, OrderPlacedHandler>();

    public void ThenRegistrationShouldNameTheDuplicateQueue()
    {
        ThenRegistrationShouldRequireOneRabbitMqCall();
        _error!.Message.ShouldContain(_queue, Case.Sensitive);
    }

    public void ThenRegistrationShouldRequireOneRabbitMqCall() =>
        _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("one UseRabbitMq call", Case.Sensitive);

    public void ThenTheFailureShouldOmitConnectionDetails()
    {
        _error!.Message.Contains(ConnectionString, StringComparison.Ordinal).ShouldBeFalse();
        _error.Message.Contains(_broker, StringComparison.Ordinal).ShouldBeFalse();
    }

    public void ThenTheReceiveLoopCountShouldBe(int expected) =>
        _services.Count(descriptor => descriptor.ServiceType == typeof(RabbitMqReceiveLoop)).ShouldBe(expected);

    public void ThenResolutionShouldFailWithAUriFormatError() => _error.ShouldBeOfType<UriFormatException>();

    public void ThenRegistrationShouldRequireASource() =>
        _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("needs a source", Case.Sensitive);

    private void RegisterEventReceiver(string queue) =>
        _services.AddRoute66(routes => routes.UseRabbitMq(ConnectionString, broker =>
            broker.Receive<OrderPlaced>().WithHandler<OrderPlacedHandler>().From(queue)));

    private void CheckRegistration<TService, TImplementation>()
    {
        var registration = _services.Where(d => d.ServiceType == typeof(TService)).ShouldHaveSingleItem();
        registration.ImplementationType.ShouldBe(typeof(TImplementation));
        registration.Lifetime.ShouldBe(ServiceLifetime.Transient);
    }
}
