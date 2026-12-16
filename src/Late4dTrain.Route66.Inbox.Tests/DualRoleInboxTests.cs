using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Inbox.Tests;

public class DualRoleInboxTests
{
    private readonly Handler _subscriber = new();
    private IServiceCollection _services = null!;
    private Exception? _sendError;

    [Theory]
    [AutoData]
    public void PublishingWithoutSubscribersLeavesTheIdAvailableWhenASubscriberReturns(string messageId)
    {
        this.Given(_ => GivenAnEventWasPublishedWithoutSubscribers(messageId))
            .When(_ => WhenASubscriberReturnsAndReceivesTwoRedeliveries(messageId))
            .Then(_ => ThenTheSubscriberShouldRunOnce())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AnUnavailableInboxBlocksSendButAllowsPublishWithoutSubscribers(string failureMessage)
    {
        this.Given(_ => GivenAnUnavailableInboxAndNoEventSubscribers(failureMessage))
            .When(_ => WhenPublishingAndThenSendingTheSameContract())
            .Then(_ => ThenOnlyTheCommandShouldReportTheInboxFailure(failureMessage))
            .BDDfy();
    }

    private async Task GivenAnEventWasPublishedWithoutSubscribers(string messageId)
    {
        var store = new InMemoryInboxStore();
        _services = Configure(options => options.UseStore(store));
        _services.RemoveAll<IEventHandler<CommandAndEvent>>();
        await using var empty = _services.BuildServiceProvider();
        await PublishAsync(empty, messageId);
    }

    private async Task WhenASubscriberReturnsAndReceivesTwoRedeliveries(string messageId)
    {
        _services.AddSingleton<IEventHandler<CommandAndEvent>>(_subscriber);
        await using var restored = _services.BuildServiceProvider();
        await PublishAsync(restored, messageId);
        await PublishAsync(restored, messageId);
    }

    private static async Task PublishAsync(IServiceProvider provider, string messageId)
    {
        using var incoming = MessageScope.BeginSendingAs(new MessageMetadata(messageId, "conversation", null));
        await provider.GetRequiredService<IEventRouter>().PublishAsync(new CommandAndEvent());
    }

    private void ThenTheSubscriberShouldRunOnce() => _subscriber.Calls.ShouldBe(1);

    private void GivenAnUnavailableInboxAndNoEventSubscribers(string failureMessage)
    {
        _services = Configure(options => options.UseStore(_ => throw new IOException(failureMessage)));
        _services.RemoveAll<IEventHandler<CommandAndEvent>>();
    }

    private async Task WhenPublishingAndThenSendingTheSameContract()
    {
        await using var provider = _services.BuildServiceProvider();
        var router = provider.GetRequiredService<IRoute66Router>();
        await router.PublishAsync(new CommandAndEvent());
        _sendError = await Record.ExceptionAsync(() => router.SendAsync(new CommandAndEvent()));
    }

    private void ThenOnlyTheCommandShouldReportTheInboxFailure(string failureMessage) =>
        _sendError.ShouldBeOfType<IOException>().Message.ShouldBe(failureMessage);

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
