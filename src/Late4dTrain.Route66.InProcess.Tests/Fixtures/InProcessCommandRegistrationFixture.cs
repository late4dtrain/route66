using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.InProcess.Tests.Fixtures;

public class InProcessCommandRegistrationFixture
{
    private IServiceCollection _services = new ServiceCollection();
    private ServiceProvider? _serviceProvider;
    private ICommandRouter? _commandRouter;
    private Guid _dinnerId;
    private CreateDinner? _createDinnerCommand;
    private Func<Task>? _commandAction;
    private Action? _configureAction;

    public void GivenCreateDinnerHandlerIsRegisteredForInProcess()
    {
        _services = new ServiceCollection();
        _services.AddSingleton<CommandInvocationRecorder>();
        _services.AddTransient<ICommandHandler<CreateDinner>, CreateDinnerHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<CreateDinner>();
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
        _commandRouter = _serviceProvider.GetRequiredService<ICommandRouter>();
    }

    public void GivenCreateAndCancelHandlersAreInContainerButOnlyCreateIsRegistered()
    {
        _services = new ServiceCollection();
        _services.AddTransient<ICommandHandler<CreateDinner>, CreateDinnerHandler>();
        _services.AddTransient<ICommandHandler<CancelDinner>, CancelDinnerHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<CreateDinner>();
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
        _commandRouter = _serviceProvider.GetRequiredService<ICommandRouter>();
    }

    public void GivenCreateDinnerIsRegisteredTwiceForInProcess()
    {
        _services = new ServiceCollection();
        _services.AddSingleton<CommandInvocationRecorder>();
        _services.AddTransient<ICommandHandler<CreateDinner>, CreateDinnerHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<CreateDinner>();
                inProcessOptions.RegisterHandlersFor<CreateDinner>();
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
        _commandRouter = _serviceProvider.GetRequiredService<ICommandRouter>();
    }

    public void GivenCreateDinnerHandlerIsScopedAndScopesAreValidated()
    {
        _services = new ServiceCollection();
        _services.AddSingleton<CommandInvocationRecorder>();
        _services.AddScoped<ICommandHandler<CreateDinner>, CreateDinnerHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<CreateDinner>();
            });
        });

        _serviceProvider = _services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        _commandRouter = _serviceProvider.GetRequiredService<ICommandRouter>();
    }

    public void GivenRejectDinnerHandlerThrowsSynchronously()
    {
        _services = new ServiceCollection();
        _services.AddTransient<ICommandHandler<RejectDinner>, RejectDinnerHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<RejectDinner>();
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
        _commandRouter = _serviceProvider.GetRequiredService<ICommandRouter>();
    }

    public void GivenMultipleCreateDinnerHandlersAreRegisteredForInProcess()
    {
        _services = new ServiceCollection();
        _services.AddTransient<ICommandHandler<CreateDinner>, CreateDinnerHandler>();
        _services.AddTransient<ICommandHandler<CreateDinner>, CreateDinnerSecondHandler>();

        _configureAction = () =>
            _services.AddRoute66(route66Options =>
            {
                route66Options.UseInProcess(inProcessOptions =>
                {
                    inProcessOptions.RegisterHandlersFor<CreateDinner>();
                });
            });
    }

    public void WhenSendingCreateDinnerCommand()
    {
        _dinnerId = Guid.NewGuid();
        _createDinnerCommand = new CreateDinner(_dinnerId);
        _commandRouter!.SendAsync(_createDinnerCommand).GetAwaiter().GetResult();
    }

    public void WhenSendingCancelDinnerCommand()
    {
        _commandAction = async () => await _commandRouter!.SendAsync(new CancelDinner(Guid.NewGuid()));
    }

    public void WhenSendingRejectDinnerCommand()
    {
        _commandAction = async () => await _commandRouter!.SendAsync(new RejectDinner(Guid.NewGuid()));
    }

    public void WhenConfiguringInProcessWithDuplicateCommandHandlers()
    {
        // The assertion is intentionally deferred to Then for readability.
    }

    public void ThenCreateDinnerHandlerShouldBeInvokedWithExpectedCommand()
    {
        var recorder = _serviceProvider!.GetRequiredService<CommandInvocationRecorder>();

        recorder.WasInvoked.Should().BeTrue();
        recorder.LastDinnerId.Should().Be(_dinnerId);
        recorder.LastCommand.Should().BeSameAs(_createDinnerCommand);
    }

    public void ThenSendingCancelDinnerShouldThrowRouteNotFound()
    {
        _commandAction.Should().NotBeNull();

        _commandAction!
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("No route found for command type*")
            .GetAwaiter()
            .GetResult();
    }

    public void ThenSendingRejectDinnerShouldFailWithTheHandlersOwnException()
    {
        _commandAction.Should().NotBeNull();

        _commandAction!
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithMessage("Dinner rejected")
            .GetAwaiter()
            .GetResult();
    }

    public void ThenConfigurationShouldFailWithMultipleCommandHandlerError()
    {
        _configureAction.Should().NotBeNull();

        _configureAction!
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("Multiple command handlers registered for command type*");
    }

    public sealed record CreateDinner(Guid DinnerId) : ICommand
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record CancelDinner(Guid DinnerId) : ICommand
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record RejectDinner(Guid DinnerId) : ICommand
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed class CommandInvocationRecorder
    {
        public bool WasInvoked { get; private set; }
        public Guid? LastDinnerId { get; private set; }
        public CreateDinner? LastCommand { get; private set; }

        public void Record(CreateDinner command)
        {
            WasInvoked = true;
            LastDinnerId = command.DinnerId;
            LastCommand = command;
        }
    }

    public sealed class CreateDinnerHandler : ICommandHandler<CreateDinner>
    {
        private readonly CommandInvocationRecorder _recorder;

        public CreateDinnerHandler(CommandInvocationRecorder recorder)
        {
            _recorder = recorder;
        }

        public Task HandleAsync(CreateDinner command, CancellationToken cancellationToken = default)
        {
            _recorder.Record(command);
            return Task.CompletedTask;
        }
    }

    public sealed class CancelDinnerHandler : ICommandHandler<CancelDinner>
    {
        public Task HandleAsync(CancelDinner command, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    public sealed class CreateDinnerSecondHandler : ICommandHandler<CreateDinner>
    {
        public Task HandleAsync(CreateDinner command, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    // Not async on purpose: the exception is thrown before any Task exists.
    public sealed class RejectDinnerHandler : ICommandHandler<RejectDinner>
    {
        public Task HandleAsync(RejectDinner command, CancellationToken cancellationToken = default)
        {
            throw new ArgumentException("Dinner rejected");
        }
    }
}
