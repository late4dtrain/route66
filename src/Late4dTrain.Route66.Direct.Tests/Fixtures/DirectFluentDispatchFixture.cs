using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;

namespace Late4dTrain.Route66.Direct.Tests.Fixtures;

public class DirectFluentDispatchFixture
{
    private readonly ServiceCollection _services = new();
    private readonly Recorder _recorder = new();
    private Action<Route66Builder> _configure = null!;
    private Exception? _error;
    private int _count;
    private int _checks;

    public DirectFluentDispatchFixture()
    {
        _services.AddSingleton(_recorder);
        _services.AddScoped<ScopeMarker>();
    }

    private void Direct(Action<Route66DirectOptions> configure) =>
        _configure = routes => routes.UseDirect(configure);

    public void GivenPingIsReceivedWithItsHandler() =>
        Direct(direct => direct.Receive<Ping>().WithHandler<PingHandler>());

    public void GivenPingIsBothReceivedAndSent() => Direct(direct =>
    {
        direct.Receive<Ping>().WithHandler<PingHandler>();
        direct.Send<Ping>();
    });

    public void GivenACountQueryAndTwoPongSubscribers() => Direct(direct =>
    {
        direct.Receive<ReadCount>().WithHandler<ReadCountHandler>();
        direct.Receive<Pong>().WithHandler<FirstPongHandler>().WithHandler<SecondPongHandler>();
        direct.Query<ReadCount>();
        direct.Publish<Pong>();
    });

    public void GivenAScopedPongHandler() => _services.AddScoped<IEventHandler<Pong>, FirstPongHandler>();

    public void GivenTwoDifferentPingHandlers() => Direct(direct =>
    {
        direct.Receive<Ping>().WithHandler<PingHandler>().WithHandler<OtherPingHandler>();
        direct.Send<Ping>();
    });

    public void GivenPingHasAnExistingHandler()
    {
        _services.AddTransient<ICommandHandler<Ping>, PingHandler>();
        Direct(direct =>
        {
            direct.Receive<Ping>();
            direct.Send<Ping>();
        });
    }

    public void GivenACommandHandlerForTheQuery() => Direct(direct =>
    {
        direct.Receive<ReadCount>().WithHandler<PingHandler>();
        direct.Query<ReadCount>();
    });

    public void GivenPingIsDeclaredAsAQuery() => Direct(direct => direct.Query<Ping>());

    public void GivenAnEventHandlerForADualRoleMessage() =>
        _services.AddTransient<IEventHandler<CommandAndEvent>, CommandAndEventEventHandler>();

    public void GivenAKeyedPingHandler() => _services.AddKeyedTransient<ICommandHandler<Ping>, PingHandler>("key");

    public void GivenOnlyAKeyedHandlerForSend()
    {
        _services.AddKeyedTransient<ICommandHandler<Ping>, OtherPingHandler>("key");
        Direct(direct => direct.Send<Ping>());
    }

    public void GivenNestedRegistrationsForAllThreeRoutes()
    {
        _configure = outer =>
        {
            outer.UseDirect(direct =>
            {
                direct.Receive<Ping>().WithHandler<PingHandler>();
                direct.Receive<ReadCount>().WithHandler<ReadCountHandler>();
            });
            outer.Services.AddRoute66(inner => inner.UseDirect(direct =>
                direct.Receive<Pong>().WithHandler<FirstPongHandler>()));
        };
    }

    public void GivenAnEarlierPingRoute() => _services.AddRoute66(routes => routes.UseDirect(direct =>
        direct.Receive<Ping>().WithHandler<OtherPingHandler>()));

    public void AndAnotherPingHandlerIsAdded() => _services.AddTransient<ICommandHandler<Ping>, PingHandler>();

    public void GivenAnEarlierQueryFromConfiguration() =>
        _services.AddRoute66(new ConfigurationBuilder().Build(), routes => routes.UseDirect(direct =>
            direct.Receive<ReadCount>().WithHandler<ReadCountHandler>()));

    public void GivenAnEarlierQuery() => _services.AddRoute66(routes => routes.UseDirect(direct =>
        direct.Receive<ReadCount>().WithHandler<ReadCountHandler>()));

    public void AndOnlyAKeyedQueryHandlerRemains()
    {
        _services.RemoveAll<IQueryHandler<ReadCount, int>>();
        _services.AddKeyedTransient<IQueryHandler<ReadCount, int>, ReadCountHandler>("key");
    }

    public void GivenAPingRouteWithACustomCheck() => _services.AddRoute66(routes =>
    {
        routes.AddRegistrationCheck(() => _checks++);
        routes.UseDirect(direct => direct.Receive<Ping>().WithHandler<OtherPingHandler>());
    });

    public void WhenRegisteringDirectRoutes() => _services.AddRoute66(_configure);

    public void WhenAttemptingRegistration() => _error = Record.Exception(WhenRegisteringDirectRoutes);

    public void WhenRegisteringThatSubscriberTwice() => _services.AddRoute66(routes => routes.UseDirect(direct =>
    {
        direct.Receive<Pong>().WithHandler<FirstPongHandler>();
        direct.Receive<Pong>().WithHandler<FirstPongHandler>();
        direct.Publish<Pong>();
    }));

    public void WhenRegisteringItsCommandAndEventRoutes() => _services.AddRoute66(routes => routes.UseDirect(direct =>
    {
        direct.Receive<CommandAndEvent>().WithHandler<CommandAndEventCommandHandler>();
        direct.Send<CommandAndEvent>();
        direct.Publish<CommandAndEvent>();
    }));

    public void WhenRegisteringFromConfiguration() =>
        _error = Record.Exception(() => _services.AddRoute66(new ConfigurationBuilder().Build()));

    public void WhenRegisteringASecondQueryHandler() =>
        _error = Record.Exception(() => _services.AddRoute66(routes =>
            routes.Services.AddTransient<IQueryHandler<ReadCount, int>, ReadCountHandler>()));

    public void WhenRegisteringAgain() => _error = Record.Exception(() => _services.AddRoute66(_ => { }));

    public void WhenAddingAPongRoute() => _services.AddRoute66(routes => routes.UseDirect(direct => direct.Publish<Pong>()));

    private ServiceProvider Build()
    {
        WhenRegisteringDirectRoutes();
        return _services.BuildServiceProvider(validateScopes: true);
    }

    public async Task WhenSendingPing()
    {
        await using var provider = Build();
        await provider.GetRequiredService<ICommandRouter>().SendAsync(new Ping());
    }

    public async Task WhenSendingPingTwice()
    {
        await using var provider = Build();
        var router = provider.GetRequiredService<ICommandRouter>();
        await router.SendAsync(new Ping());
        await router.SendAsync(new Ping());
    }

    public async Task WhenQueryingThenPublishing()
    {
        await using var provider = Build();
        _count = await provider.GetRequiredService<IQueryRouter>().QueryAsync<ReadCount, int>(new ReadCount());
        await provider.GetRequiredService<IEventRouter>().PublishAsync(new Pong());
    }

    public async Task WhenSendingPublishingAndQuerying()
    {
        await using var provider = Build();
        var router = provider.GetRequiredService<IRoute66Router>();
        await router.SendAsync(new Ping());
        await router.PublishAsync(new Pong());
        _count = await router.QueryAsync<ReadCount, int>(new ReadCount());
    }

    public void ThenPingHasATransientHandler() =>
        _services.ShouldContain(d => d.ServiceType == typeof(ICommandHandler<Ping>) && !d.IsKeyedService
            && d.ImplementationType == typeof(PingHandler) && d.Lifetime == ServiceLifetime.Transient);

    public void ThenPingHasOneHandler() =>
        _services.Where(d => d.ServiceType == typeof(ICommandHandler<Ping>)).ShouldHaveSingleItem();

    public void ThenPingWasHandledOnce() => _recorder.ScopeIds.ShouldHaveSingleItem();

    public void AndEachDispatchUsedADifferentScope()
    {
        _recorder.ScopeIds.Count.ShouldBe(2);
        _recorder.ScopeIds[0].ShouldNotBe(_recorder.ScopeIds[1]);
    }

    public void ThenTheCountIsSeven() => _count.ShouldBe(7);

    public void AndSubscribersRanInOrder() => _recorder.Events.ShouldBe(new[] { "first", "second" });

    public void AndTheNestedSubscriberRanOnce() => _recorder.Events.ShouldBe(new[] { "first" });

    public void ThenTheSingleSubscriberRemainsScoped() =>
        _services.Where(d => d.ServiceType == typeof(IEventHandler<Pong>)).ShouldHaveSingleItem()
            .Lifetime.ShouldBe(ServiceLifetime.Scoped);

    public void ThenRegistrationFailsWith(string message) =>
        _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain(message, Case.Sensitive);

    public void ThenBothRolesKeepTheirHandlers()
    {
        _services.ShouldContain(d => d.ServiceType == typeof(ICommandHandler<CommandAndEvent>)
            && d.ImplementationType == typeof(CommandAndEventCommandHandler));
        _services.ShouldContain(d => d.ServiceType == typeof(IEventHandler<CommandAndEvent>)
            && d.ImplementationType == typeof(CommandAndEventEventHandler));
    }

    public void ThenTheCustomCheckRanOnce() => _checks.ShouldBe(1);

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
