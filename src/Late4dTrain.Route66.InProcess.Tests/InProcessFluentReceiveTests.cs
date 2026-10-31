using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.InProcess.Tests;

public class InProcessFluentReceiveTests
{
    [Fact]
    public async Task Receive_RegistersTransientCommandHandlerAndResolvesScopedDependenciesPerDispatch()
    {
        var services = new ServiceCollection();
        services.AddSingleton<Recorder>();
        services.AddScoped<ScopeMarker>();
        services.AddRoute66(route66 => route66.UseInProcess(inProcess =>
            inProcess.Receive<Ping>().WithHandler<PingHandler>().FromDependencyInjection()));

        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(ICommandHandler<Ping>)
            && descriptor.ImplementationType == typeof(PingHandler)
            && descriptor.Lifetime == ServiceLifetime.Transient);

        using var provider = services.BuildServiceProvider(validateScopes: true);
        var router = provider.GetRequiredService<ICommandRouter>();
        await router.SendAsync(new Ping());
        await router.SendAsync(new Ping());

        var scopeIds = provider.GetRequiredService<Recorder>().ScopeIds;
        Assert.Equal(2, scopeIds.Count);
        Assert.NotEqual(scopeIds[0], scopeIds[1]);
    }

    [Fact]
    public async Task Receive_RegistersQueryAndAllEventHandlers()
    {
        var services = new ServiceCollection();
        services.AddSingleton<Recorder>();
        services.AddRoute66(route66 => route66.UseInProcess(inProcess =>
        {
            inProcess.Receive<ReadCount>().WithHandler<ReadCountHandler>().FromDependencyInjection();
            inProcess.Receive<Pong>()
                .WithHandler<FirstPongHandler>()
                .WithHandler<SecondPongHandler>()
                .FromDependencyInjection();
        }));

        using var provider = services.BuildServiceProvider();
        Assert.Equal(7, await provider.GetRequiredService<IQueryRouter>().QueryAsync<ReadCount, int>(new ReadCount()));
        await provider.GetRequiredService<IEventRouter>().PublishAsync(new Pong());
        Assert.Equal(new[] { "first", "second" }, provider.GetRequiredService<Recorder>().Events);
    }

    [Fact]
    public void Receive_RepeatedHandlerPairKeepsExistingLifetimeAndDoesNotDuplicateEvent()
    {
        var services = new ServiceCollection();
        services.AddScoped<IEventHandler<Pong>, FirstPongHandler>();
        services.AddRoute66(route66 => route66.UseInProcess(inProcess =>
        {
            inProcess.Receive<Pong>().WithHandler<FirstPongHandler>().FromDependencyInjection();
            inProcess.Receive<Pong>().WithHandler<FirstPongHandler>().FromDependencyInjection();
        }));

        var registration = Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IEventHandler<Pong>));
        Assert.Equal(ServiceLifetime.Scoped, registration.Lifetime);
    }

    [Fact]
    public void Receive_DistinctCommandHandlersStillFailTheExactlyOneCheck()
    {
        var services = new ServiceCollection();
        var exception = Assert.Throws<InvalidOperationException>(() => services.AddRoute66(route66 =>
            route66.UseInProcess(inProcess => inProcess.Receive<Ping>()
                .WithHandler<PingHandler>()
                .WithHandler<OtherPingHandler>()
                .FromDependencyInjection())));

        Assert.Contains("Multiple command handlers", exception.Message);
    }

    [Fact]
    public void Receive_WithHandlerWithoutSourceFailsBeforeRegisteringService()
    {
        var services = new ServiceCollection();
        var exception = Assert.Throws<InvalidOperationException>(() => services.AddRoute66(route66 =>
            route66.UseInProcess(inProcess => inProcess.Receive<Ping>().WithHandler<PingHandler>())));

        Assert.Contains("needs a source", exception.Message);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(ICommandHandler<Ping>));
    }

    [Fact]
    public void Receive_InvalidHandlerForQueryFailsAtRegistration()
    {
        var services = new ServiceCollection();
        var exception = Assert.Throws<InvalidOperationException>(() => services.AddRoute66(route66 =>
            route66.UseInProcess(inProcess => inProcess.Receive<ReadCount>()
                .WithHandler<PingHandler>().FromDependencyInjection())));

        Assert.Contains("IQueryHandler", exception.Message);
    }

    [Fact]
    public void Receive_KeyedRegistrationDoesNotHideTheAutomaticHandler()
    {
        var services = new ServiceCollection();
        services.AddKeyedTransient<ICommandHandler<Ping>, PingHandler>("key");

        var exception = Assert.Throws<InvalidOperationException>(() => services.AddRoute66(route66 =>
            route66.UseInProcess(inProcess => inProcess.Receive<Ping>()
                .WithHandler<PingHandler>().FromDependencyInjection())));

        Assert.Contains("Multiple command handlers", exception.Message);
    }

    public sealed record Ping : ICommand;
    public sealed record Pong : IEvent;
    public sealed record ReadCount : IQuery<int>;

    public sealed class ScopeMarker { public Guid Id { get; } = Guid.NewGuid(); }

    public sealed class Recorder
    {
        public List<Guid> ScopeIds { get; } = new();
        public List<string> Events { get; } = new();
    }

    public sealed class PingHandler(ScopeMarker marker, Recorder recorder) : ICommandHandler<Ping>
    {
        public Task HandleAsync(IMessageContext<Ping> context, CancellationToken cancellationToken = default)
        {
            recorder.ScopeIds.Add(marker.Id);
            return Task.CompletedTask;
        }
    }

    public sealed class OtherPingHandler : ICommandHandler<Ping>
    {
        public Task HandleAsync(IMessageContext<Ping> context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    public sealed class ReadCountHandler : IQueryHandler<ReadCount, int>
    {
        public Task<int> HandleAsync(IQueryContext<ReadCount> context, CancellationToken cancellationToken = default) => Task.FromResult(7);
    }

    public sealed class FirstPongHandler(Recorder recorder) : IEventHandler<Pong>
    {
        public Task HandleAsync(IMessageContext<Pong> context, CancellationToken cancellationToken = default)
        {
            recorder.Events.Add("first");
            return Task.CompletedTask;
        }
    }

    public sealed class SecondPongHandler(Recorder recorder) : IEventHandler<Pong>
    {
        public Task HandleAsync(IMessageContext<Pong> context, CancellationToken cancellationToken = default)
        {
            recorder.Events.Add("second");
            return Task.CompletedTask;
        }
    }
}
