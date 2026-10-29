using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

public class MixedTransportRoutingFixture
{
    // Well-formed but unreachable. Connections open on the first send, so none of these tests reach the network.
    private const string ConnectionString = "amqp://route66:route66@route66-tests.invalid:5672/";

    private IServiceCollection _services = new ServiceCollection();
    private ServiceProvider? _serviceProvider;
    private Guid _dinnerId;
    private MakeDinner? _makeDinner;
    private Func<Task>? _dispatchAction;
    private Action? _configureAction;

    public void GivenCookDinnerIsHandledInProcessAndMakeDinnerIsSentToRabbitMq()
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

            route66Options.UseRabbitMq(ConnectionString, rabbitMqOptions =>
            {
                rabbitMqOptions.Serializer = new InterceptingSerializer();
                rabbitMqOptions.Send<MakeDinner>().To("make-dinner");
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

                route66Options.UseRabbitMq(ConnectionString, rabbitMqOptions =>
                {
                    rabbitMqOptions.Send<CookDinner>().To("cook-dinner");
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

    public void WhenConfiguringRoute66()
    {
        // Intentionally empty. Assertion is in Then.
    }

    public void ThenTheInProcessHandlerShouldHandleCookDinner()
    {
        var recorder = _serviceProvider!.GetRequiredService<CookDinnerRecorder>();

        recorder.LastDinnerId.Should().Be(_dinnerId);
    }

    public void ThenMakeDinnerShouldReachTheRabbitMqTransport()
    {
        _dispatchAction.Should().NotBeNull();

        _dispatchAction!
            .Should()
            .ThrowExactlyAsync<MessageInterceptedException>()
            .GetAwaiter()
            .GetResult()
            .Which.InterceptedMessage.Should().BeSameAs(_makeDinner);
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
