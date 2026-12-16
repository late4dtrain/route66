using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Late4dTrain.Route66.Inbox.Tests;

public class DualRoleInboxTests
{
    [Fact]
    public async Task PublishingWithoutSubscribersLeavesTheIdAvailableWhenASubscriberReturns()
    {
        var store = new InMemoryInboxStore();
        var services = Configure(options => options.UseStore(store));
        services.RemoveAll<IEventHandler<CommandAndEvent>>();

        using var incoming = MessageScope.BeginSendingAs(new MessageMetadata("shared-id", "conversation", null));
        await using (var empty = services.BuildServiceProvider())
        {
            await empty.GetRequiredService<IEventRouter>().PublishAsync(new CommandAndEvent());
        }

        var subscriber = new Handler();
        services.AddSingleton<IEventHandler<CommandAndEvent>>(subscriber);
        await using var restored = services.BuildServiceProvider();
        var router = restored.GetRequiredService<IEventRouter>();
        await router.PublishAsync(new CommandAndEvent());
        await router.PublishAsync(new CommandAndEvent());

        Assert.Equal(1, subscriber.Calls);
    }

    [Fact]
    public async Task AnUnavailableInboxBlocksSendButAllowsPublishWithoutSubscribers()
    {
        var services = Configure(options => options.UseStore(_ => throw new IOException("Inbox unavailable")));
        services.RemoveAll<IEventHandler<CommandAndEvent>>();
        await using var provider = services.BuildServiceProvider();
        var router = provider.GetRequiredService<IRoute66Router>();

        await router.PublishAsync(new CommandAndEvent());
        await Assert.ThrowsAsync<IOException>(() => router.SendAsync(new CommandAndEvent()));
    }

    private static IServiceCollection Configure(Action<Route66InboxOptions> configureInbox)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ICommandHandler<CommandAndEvent>>(new Handler());
        services.AddSingleton<IEventHandler<CommandAndEvent>>(new Handler());
        services.AddRoute66(routes =>
        {
            routes.UseDirect(direct => direct.Receive<CommandAndEvent>());
            routes.UseInbox(configureInbox);
        });
        return services;
    }

    public sealed record CommandAndEvent : ICommand, IEvent;

    private sealed class Handler : ICommandHandler<CommandAndEvent>, IEventHandler<CommandAndEvent>
    {
        public int Calls { get; private set; }

        public Task HandleAsync(IMessageContext<CommandAndEvent> context, CancellationToken token)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }
}
