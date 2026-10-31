using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Direct.Tests;

public class DirectFluentDispatchTests
{
    [Fact]
    public async Task Receive_RegistersTransientHandlerAndDeclaresItsDirectRoute()
    {
        var services = new ServiceCollection();
        services.AddSingleton<Recorder>();
        services.AddScoped<ScopeMarker>();
        services.AddRoute66(route66 => route66.UseDirect(direct =>
            direct.Receive<Ping>().WithHandler<PingHandler>()));

        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(ICommandHandler<Ping>)
            && descriptor.ImplementationType == typeof(PingHandler)
            && descriptor.Lifetime == ServiceLifetime.Transient);

        using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<ICommandRouter>().SendAsync(new Ping());

        Assert.Single(provider.GetRequiredService<Recorder>().ScopeIds);
    }

    [Fact]
    public void ReceiveAndSend_KeepOneDirectRouteForTheSameMessageKind()
    {
        var services = new ServiceCollection();
        services.AddRoute66(route66 => route66.UseDirect(direct =>
        {
            direct.Receive<Ping>().WithHandler<PingHandler>();
            direct.Send<Ping>();
        }));

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(ICommandHandler<Ping>));
    }

    [Fact]
    public async Task Receive_RegistersTransientHandlerAndResolvesScopedDependenciesPerDispatch()
    {
        var services = new ServiceCollection();
        services.AddSingleton<Recorder>();
        services.AddScoped<ScopeMarker>();
        services.AddRoute66(route66 => route66.UseDirect(direct =>
        {
            direct.Receive<Ping>().WithHandler<PingHandler>();
            direct.Send<Ping>();
        }));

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
    public async Task QueryAndPublish_RegisterQueryAndAllEventHandlers()
    {
        var services = new ServiceCollection();
        services.AddSingleton<Recorder>();
        services.AddRoute66(route66 => route66.UseDirect(direct =>
        {
            direct.Receive<ReadCount>().WithHandler<ReadCountHandler>();
            direct.Receive<Pong>()
                .WithHandler<FirstPongHandler>()
                .WithHandler<SecondPongHandler>();
            direct.Query<ReadCount>();
            direct.Publish<Pong>();
        }));

        using var provider = services.BuildServiceProvider();
        Assert.Equal(7, await provider.GetRequiredService<IQueryRouter>().QueryAsync<ReadCount, int>(new ReadCount()));
        await provider.GetRequiredService<IEventRouter>().PublishAsync(new Pong());
        Assert.Equal(new[] { "first", "second" }, provider.GetRequiredService<Recorder>().Events);
    }

    [Fact]
    public void Publish_RepeatedHandlerPairKeepsExistingLifetimeAndDoesNotDuplicateEvent()
    {
        var services = new ServiceCollection();
        services.AddScoped<IEventHandler<Pong>, FirstPongHandler>();
        services.AddRoute66(route66 => route66.UseDirect(direct =>
        {
            direct.Receive<Pong>().WithHandler<FirstPongHandler>();
            direct.Receive<Pong>().WithHandler<FirstPongHandler>();
            direct.Publish<Pong>();
        }));

        var registration = Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IEventHandler<Pong>));
        Assert.Equal(ServiceLifetime.Scoped, registration.Lifetime);
    }

    [Fact]
    public void Send_DistinctCommandHandlersStillFailTheExactlyOneCheck()
    {
        var services = new ServiceCollection();
        var exception = Assert.Throws<InvalidOperationException>(() => services.AddRoute66(route66 =>
            route66.UseDirect(direct =>
            {
                direct.Receive<Ping>()
                    .WithHandler<PingHandler>()
                    .WithHandler<OtherPingHandler>();
                direct.Send<Ping>();
            })));

        Assert.Contains("Multiple command handlers", exception.Message);
    }

    [Fact]
    public async Task Send_UsesExistingHandlerWithoutWithHandler()
    {
        var services = new ServiceCollection();
        services.AddSingleton<Recorder>();
        services.AddScoped<ScopeMarker>();
        services.AddTransient<ICommandHandler<Ping>, PingHandler>();
        services.AddRoute66(route66 => route66.UseDirect(direct =>
        {
            direct.Receive<Ping>();
            direct.Send<Ping>();
        }));

        using var provider = services.BuildServiceProvider(validateScopes: true);
        await provider.GetRequiredService<ICommandRouter>().SendAsync(new Ping());

        Assert.Single(provider.GetRequiredService<Recorder>().ScopeIds);
    }

    [Fact]
    public void Query_InvalidHandlerFailsAtRegistration()
    {
        var services = new ServiceCollection();
        var exception = Assert.Throws<InvalidOperationException>(() => services.AddRoute66(route66 =>
            route66.UseDirect(direct =>
            {
                direct.Receive<ReadCount>().WithHandler<PingHandler>();
                direct.Query<ReadCount>();
            })));

        Assert.Contains("IQueryHandler", exception.Message);
    }

    [Fact]
    public void Query_NonQueryTypeFailsAtRegistration()
    {
        var services = new ServiceCollection();
        var exception = Assert.Throws<InvalidOperationException>(() => services.AddRoute66(route66 =>
            route66.UseDirect(direct => direct.Query<Ping>())));

        Assert.Contains("has to be a query", exception.Message);
    }

    [Fact]
    public void SendAndPublish_SelectTheirMatchingRoutesForAMessageWithBothKinds()
    {
        var services = new ServiceCollection();
        services.AddTransient<IEventHandler<CommandAndEvent>, CommandAndEventEventHandler>();
        services.AddRoute66(route66 => route66.UseDirect(direct =>
        {
            direct.Receive<CommandAndEvent>().WithHandler<CommandAndEventCommandHandler>();
            direct.Send<CommandAndEvent>();
            direct.Publish<CommandAndEvent>();
        }));

        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(ICommandHandler<CommandAndEvent>)
            && descriptor.ImplementationType == typeof(CommandAndEventCommandHandler));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IEventHandler<CommandAndEvent>)
            && descriptor.ImplementationType == typeof(CommandAndEventEventHandler));
    }

    [Fact]
    public void Send_KeyedRegistrationDoesNotHideTheAutomaticHandler()
    {
        var services = new ServiceCollection();
        services.AddKeyedTransient<ICommandHandler<Ping>, PingHandler>("key");

        var exception = Assert.Throws<InvalidOperationException>(() => services.AddRoute66(route66 =>
            route66.UseDirect(direct =>
            {
                direct.Receive<Ping>().WithHandler<PingHandler>();
                direct.Send<Ping>();
            })));

        Assert.Contains("Multiple command handlers", exception.Message);
    }

    public sealed record Ping : ICommand;
    public sealed record Pong : IEvent;
    public sealed record ReadCount : IQuery<int>;
    public sealed record CommandAndEvent : ICommand, IEvent;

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

    public sealed class CommandAndEventCommandHandler : ICommandHandler<CommandAndEvent>
    {
        public Task HandleAsync(IMessageContext<CommandAndEvent> context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    public sealed class CommandAndEventEventHandler : IEventHandler<CommandAndEvent>
    {
        public Task HandleAsync(IMessageContext<CommandAndEvent> context, CancellationToken cancellationToken = default) => Task.CompletedTask;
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
