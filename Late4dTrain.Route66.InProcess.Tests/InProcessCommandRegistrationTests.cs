using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.InProcess.Tests;

public class InProcessCommandRegistrationTests
{
    [Fact]
    public async Task SendAsync_WhenCommandIsRegistered_ResolvesAndExecutesMatchingHandler()
    {
        var services = new ServiceCollection();
        services.AddSingleton<CommandInvocationRecorder>();
        services.AddTransient<ICommandHandler<CreateDinner, bool>, CreateDinnerHandler>();

        services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<CreateDinner>();
            });
        });

        using var serviceProvider = services.BuildServiceProvider();
        var commandRouter = serviceProvider.GetRequiredService<ICommandRouter>();

        var dinnerId = Guid.NewGuid();
        var command = new CreateDinner(dinnerId);

        await commandRouter.SendAsync(command);

        var recorder = serviceProvider.GetRequiredService<CommandInvocationRecorder>();
        recorder.WasInvoked.Should().BeTrue();
        recorder.LastDinnerId.Should().Be(dinnerId);
        recorder.LastCommand.Should().BeSameAs(command);
    }

    [Fact]
    public async Task SendAsync_WhenOnlyCreateDinnerIsRegistered_DoesNotHandleCancelDinner()
    {
        var services = new ServiceCollection();
        services.AddTransient<ICommandHandler<CreateDinner, bool>, CreateDinnerHandler>();
        services.AddTransient<ICommandHandler<CancelDinner, bool>, CancelDinnerHandler>();

        services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<CreateDinner>();
            });
        });

        using var serviceProvider = services.BuildServiceProvider();
        var commandRouter = serviceProvider.GetRequiredService<ICommandRouter>();

        Func<Task> act = async () => await commandRouter.SendAsync(new CancelDinner(Guid.NewGuid()));

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("No route found for command type*");
    }

    [Fact]
    public async Task SendAsync_WhenCommandIsNotRegistered_ThrowsRouteNotFound()
    {
        var services = new ServiceCollection();
        services.AddTransient<ICommandHandler<CreateDinner, bool>, CreateDinnerHandler>();
        services.AddTransient<ICommandHandler<CancelDinner, bool>, CancelDinnerHandler>();

        services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<CreateDinner>();
            });
        });

        using var serviceProvider = services.BuildServiceProvider();
        var commandRouter = serviceProvider.GetRequiredService<ICommandRouter>();

        Func<Task> act = async () => await commandRouter.SendAsync(new CancelDinner(Guid.NewGuid()));

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("No route found for command type*");
    }

    [Fact]
    public void RegisterHandlersFor_WhenMultipleCommandHandlersAreRegistered_ThrowsExactlyOneRequired()
    {
        var services = new ServiceCollection();
        services.AddTransient<ICommandHandler<CreateDinner, bool>, CreateDinnerHandler>();
        services.AddTransient<ICommandHandler<CreateDinner, bool>, CreateDinnerSecondHandler>();

        Action act = () =>
            services.AddRoute66(route66Options =>
            {
                route66Options.UseInProcess(inProcessOptions =>
                {
                    inProcessOptions.RegisterHandlersFor<CreateDinner>();
                });
            });

        act.Should()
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

    public sealed class CreateDinnerHandler : ICommandHandler<CreateDinner, bool>
    {
        private readonly CommandInvocationRecorder _recorder;

        public CreateDinnerHandler(CommandInvocationRecorder recorder)
        {
            _recorder = recorder;
        }

        public Task<bool> HandleAsync(CreateDinner command, CancellationToken cancellationToken = default)
        {
            _recorder.Record(command);
            return Task.FromResult(true);
        }
    }

    public sealed class CancelDinnerHandler : ICommandHandler<CancelDinner, bool>
    {
        public Task<bool> HandleAsync(CancelDinner command, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(true);
        }
    }

    public sealed class CreateDinnerSecondHandler : ICommandHandler<CreateDinner, bool>
    {
        public Task<bool> HandleAsync(CreateDinner command, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(true);
        }
    }
}
