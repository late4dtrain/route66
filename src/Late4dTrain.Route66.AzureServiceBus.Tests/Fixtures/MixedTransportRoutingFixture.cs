using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

public class MixedTransportRoutingFixture
{
    // Well-formed but fake. Service Bus clients connect lazily, so none of these tests reach the network.
    private const string ConnectionString =
        "Endpoint=sb://route66-tests.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=cm91dGU2Ng==";

    private IServiceCollection _services = new ServiceCollection();
    private ServiceProvider? _serviceProvider;
    private Guid _dinnerId;
    private MakeDinner? _makeDinner;
    private Func<Task>? _dispatchAction;
    private Action? _configureAction;
    private IRoute66Router? _router;
    private ICommandRouter? _commandRouter;
    private IEventRouter? _eventRouter;
    private IQueryRouter? _queryRouter;

    // Direct is configured first on purpose: each transport used to register its own router, and the last one won.
    public void GivenCookDinnerIsHandledDirectAndMakeDinnerIsSentToServiceBus()
    {
        _services = new ServiceCollection();
        _services.AddSingleton<CookDinnerRecorder>();
        _services.AddTransient<ICommandHandler<CookDinner>, CookDinnerHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseDirect(directOptions =>
            {
                directOptions.Send<CookDinner>();
            });

            route66Options.UseAzureServiceBus(ConnectionString, azureServiceBusOptions =>
            {
                azureServiceBusOptions.Serializer = new InterceptingSerializer();
                azureServiceBusOptions.Send<MakeDinner>().To("make-dinner");
                azureServiceBusOptions.Publish<DinnerIsReady>().To("dinner-is-ready");
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
    }

    public void GivenEachTransportIsConfiguredInItsOwnAddRoute66Call()
    {
        _services = new ServiceCollection();
        _services.AddSingleton<CookDinnerRecorder>();
        _services.AddTransient<ICommandHandler<CookDinner>, CookDinnerHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseDirect(directOptions =>
            {
                directOptions.Send<CookDinner>();
            });
        });

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseAzureServiceBus(ConnectionString, azureServiceBusOptions =>
            {
                azureServiceBusOptions.Send<MakeDinner>().To("make-dinner");
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
    }

    public void GivenCookDinnerIsRoutedByBothTransports()
    {
        _services = new ServiceCollection();
        _services.AddTransient<ICommandHandler<CookDinner>, CookDinnerHandler>();

        _configureAction = () =>
            _services.AddRoute66(route66Options =>
            {
                route66Options.UseDirect(directOptions =>
                {
                    directOptions.Send<CookDinner>();
                });

                route66Options.UseAzureServiceBus(ConnectionString, azureServiceBusOptions =>
                {
                    azureServiceBusOptions.Send<CookDinner>().To("cook-dinner");
                });
            });
    }

    public void WhenSendingCookDinnerCommand()
    {
        _dinnerId = Guid.NewGuid();
        var commandRouter = _serviceProvider!.GetRequiredService<ICommandRouter>();
        commandRouter.SendAsync(new CookDinner(_dinnerId)).GetAwaiter().GetResult();
    }

    public void WhenSendingMakeDinnerCommand()
    {
        _makeDinner = new MakeDinner(Guid.NewGuid());
        var commandRouter = _serviceProvider!.GetRequiredService<ICommandRouter>();
        _dispatchAction = async () => await commandRouter.SendAsync(_makeDinner);
    }

    public void WhenResolvingEveryRouterInterface()
    {
        var serviceProvider = _serviceProvider!;
        _router = serviceProvider.GetRequiredService<IRoute66Router>();
        _commandRouter = serviceProvider.GetRequiredService<ICommandRouter>();
        _eventRouter = serviceProvider.GetRequiredService<IEventRouter>();
        _queryRouter = serviceProvider.GetRequiredService<IQueryRouter>();
    }

    public void WhenConfiguringRoute66()
    {
        // Intentionally empty. Assertion is in Then.
    }

    public void ThenTheDirectHandlerShouldHandleCookDinner()
    {
        var recorder = _serviceProvider!.GetRequiredService<CookDinnerRecorder>();

        recorder.LastDinnerId.ShouldBe(_dinnerId);
    }

    public void ThenMakeDinnerShouldReachTheServiceBusTransport()
    {
        _dispatchAction.ShouldNotBeNull();

        _dispatchAction!
            .ShouldThrowAsync<MessageInterceptedException>().GetAwaiter().GetResult().ShouldBeOfType<MessageInterceptedException>().InterceptedMessage.ShouldBeSameAs(_makeDinner);
    }

    public void ThenEveryRouterInterfaceShouldResolveToTheSameRouter()
    {
        _router.ShouldNotBeNull();
        _commandRouter.ShouldBeSameAs(_router);
        _eventRouter.ShouldBeSameAs(_router);
        _queryRouter.ShouldBeSameAs(_router);
    }

    public void ThenConfigurationShouldFailWithMultipleRoutesError()
    {
        _configureAction.ShouldNotBeNull();

        _configureAction!
            .ShouldThrow<InvalidOperationException>().Message.ShouldMatchMessage("Multiple routes registered for command type*CookDinner. Exactly one route is required.");
    }

    public sealed record CookDinner(Guid DinnerId) : ICommand;

    public sealed record MakeDinner(Guid DinnerId) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    public sealed class CookDinnerRecorder
    {
        public Guid? LastDinnerId { get; private set; }

        public void Record(CookDinner command)
        {
            LastDinnerId = command.DinnerId;
        }
    }

    public sealed class CookDinnerHandler : ICommandHandler<CookDinner>
    {
        private readonly CookDinnerRecorder _recorder;

        public CookDinnerHandler(CookDinnerRecorder recorder)
        {
            _recorder = recorder;
        }

        public Task HandleAsync(IMessageContext<CookDinner> context, CancellationToken cancellationToken = default)
        {
            _recorder.Record(context.Message);
            return Task.CompletedTask;
        }
    }
}
