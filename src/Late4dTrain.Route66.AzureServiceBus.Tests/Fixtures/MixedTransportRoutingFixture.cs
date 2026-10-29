using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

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
    private IRouter? _router;
    private ICommandRouter? _commandRouter;
    private IEventRouter? _eventRouter;
    private IQueryRouter? _queryRouter;

    // In-process is configured first on purpose: each transport used to register its own router, and the last one won.
    public void GivenCookDinnerIsHandledInProcessAndMakeDinnerIsSentToServiceBus()
    {
        _services = new ServiceCollection();
        _services.AddSingleton<CookDinnerRecorder>();
        _services.AddTransient<ICommandHandler<CookDinner>, CookDinnerHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<CookDinner>();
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
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<CookDinner>();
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
                route66Options.UseInProcess(inProcessOptions =>
                {
                    inProcessOptions.RegisterHandlersFor<CookDinner>();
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
        _router = serviceProvider.GetRequiredService<IRouter>();
        _commandRouter = serviceProvider.GetRequiredService<ICommandRouter>();
        _eventRouter = serviceProvider.GetRequiredService<IEventRouter>();
        _queryRouter = serviceProvider.GetRequiredService<IQueryRouter>();
    }

    public void WhenConfiguringRoute66()
    {
        // Intentionally empty. Assertion is in Then.
    }

    public void ThenTheInProcessHandlerShouldHandleCookDinner()
    {
        var recorder = _serviceProvider!.GetRequiredService<CookDinnerRecorder>();

        recorder.LastDinnerId.Should().Be(_dinnerId);
    }

    public void ThenMakeDinnerShouldReachTheServiceBusTransport()
    {
        _dispatchAction.Should().NotBeNull();

        _dispatchAction!
            .Should()
            .ThrowExactlyAsync<MessageInterceptedException>()
            .GetAwaiter()
            .GetResult()
            .Which.InterceptedMessage.Should().BeSameAs(_makeDinner);
    }

    public void ThenEveryRouterInterfaceShouldResolveToTheSameRouter()
    {
        _router.Should().NotBeNull();
        _commandRouter.Should().BeSameAs(_router);
        _eventRouter.Should().BeSameAs(_router);
        _queryRouter.Should().BeSameAs(_router);
    }

    public void ThenConfigurationShouldFailWithMultipleRoutesError()
    {
        _configureAction.Should().NotBeNull();

        _configureAction!
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("Multiple routes registered for command type*CookDinner. Exactly one route is required.");
    }

    public sealed record CookDinner(Guid DinnerId) : ICommand
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record MakeDinner(Guid DinnerId) : ICommand
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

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

        public Task HandleAsync(CookDinner command, CancellationToken cancellationToken = default)
        {
            _recorder.Record(command);
            return Task.CompletedTask;
        }
    }
}
