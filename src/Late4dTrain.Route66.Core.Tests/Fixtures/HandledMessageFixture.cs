using System.Diagnostics.Metrics;
using System.Text;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Shouldly;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class HandledMessageFixture
{
    private const string PlaceOrderType = "com.late4dtrain.order.place.v1";
    private static readonly TimeSpan Window = TimeSpan.FromHours(2);

    private readonly InMemoryDistributedCache _cache = new();
    private readonly Handled _handled = new();
    private readonly List<ReceiveResult> _results = new();
    private readonly List<ReceivedMessageProcessor> _applications = new();
    private readonly FakeLogger<ReceivedMessageProcessor> _logger = new();
    private MetricCollector<long>? _skippedMessages;
    private Action? _action;

    public void GivenAnApplicationThatRemembersHandledMessages()
    {
        _applications.Add(BuildApplication("https://late4dtrain.com/kitchen"));
    }

    public void GivenAnotherApplicationSharingTheCache()
    {
        _applications.Add(BuildApplication("https://late4dtrain.com/billing"));
    }

    public void GivenItsHandlerFailsTheFirstTime()
    {
        _handled.FailuresToGo = 1;
    }

    public void GivenTheCacheCantBeReached()
    {
        _cache.FailWith = new InvalidOperationException("The cache is down.");
    }

    public void WhenPlaceOrderIsDeliveredTwice()
    {
        Deliver(_applications[0]);
        Deliver(_applications[0]);
    }

    public void WhenPlaceOrderIsDeliveredToBothApplications()
    {
        Deliver(_applications[0]);
        Deliver(_applications[1]);
    }

    public void WhenBothOrdersAreDeliveredTwice(string firstSource, string firstId, string secondSource, string secondId)
    {
        Deliver(_applications[0], firstSource, firstId);
        Deliver(_applications[0], secondSource, secondId);
        Deliver(_applications[0], firstSource, firstId);
        Deliver(_applications[0], secondSource, secondId);
    }

    public void ThenEachOrderShouldHaveBeenHandledOnce(string firstId, string secondId)
    {
        _handled.MessageIds.ShouldBe(new[] { firstId, secondId });
        _results.Count().ShouldBe(4);
        foreach (var result in _results)
        {
            result.IsHandled.ShouldBeTrue();
        }
        _cache.Entries.Count().ShouldBe(2);
    }

    public void WhenRememberHandledMessagesIsGivenAWindowOf(TimeSpan window)
    {
        var services = new ServiceCollection();
        _action = () => services.AddRoute66(route66Options => route66Options.RememberHandledMessages(window));
    }

    public void WhenTheStoreIsResolvedWithoutACache()
    {
        var services = new ServiceCollection();
        services.AddRoute66(route66Options => route66Options.RememberHandledMessages(Window));
        var serviceProvider = services.BuildServiceProvider();
        _action = () => serviceProvider.GetRequiredService<IHandledMessageStore>();
    }

    public void ThenTheHandlerShouldHaveRun(int times)
    {
        _handled.MessageIds.Count().ShouldBe(times);
    }

    public void ThenBothDeliveriesShouldBeSettledAsHandled()
    {
        _results.Count().ShouldBe(2);
        foreach (var result in _results)
        {
            result.IsHandled.ShouldBeTrue();
        }
    }

    public void ThenTheMessageShouldBeRememberedUnderTheApplicationsSourceForTheWindow()
    {
        var entry = _cache.Entries.ShouldHaveSingleItem();

        entry.Key.ShouldStartWith("route66:handled-v2:https://late4dtrain.com/kitchen:", Case.Sensitive);
        entry.Value.Options.AbsoluteExpirationRelativeToNow.ShouldBe(Window);
    }

    public void ThenTheSecondDeliveryShouldBeLoggedAndCountedAsSkipped()
    {
        var record = _logger.Collector.GetSnapshot().Where(log => log.Id.Id == 1003).ShouldHaveSingleItem();
        record.Level.ShouldBe(LogLevel.Information);
        record.GetStructuredStateValue("MessageId").ShouldBe("order-message-1");

        _skippedMessages!.GetMeasurementSnapshot().ShouldHaveSingleItem().Tags.ShouldContainKeyAndValue("route66.message.type", typeof(PlaceOrder).FullName);
        _skippedMessages!.GetMeasurementSnapshot().ShouldHaveSingleItem().Tags.ShouldContainKeyAndValue("route66.skip_reason", "already_handled");
    }

    public void ThenTheFailuresToReachTheCacheShouldBeLoggedAsWarnings()
    {
        _logger.Collector.GetSnapshot().Where(log => log.Level == LogLevel.Warning).Select(log => log.Id.Id)
            .ShouldBe(new[] { 1004, 1005, 1004, 1005 });
    }

    public void ThenItShouldFailWith<TException>(string message) where TException : Exception
    {
        _action.ShouldNotBeNull().ShouldThrow<TException>().Message.ShouldMatchMessage(message);
    }

    private ReceivedMessageProcessor BuildApplication(string source)
    {
        var services = new ServiceCollection();
        services.AddMetrics();
        services.AddSingleton(_handled);
        services.AddSingleton<IDistributedCache>(_cache);
        services.AddTransient<ICommandHandler<PlaceOrder>, PlaceOrderHandler>();
        services.AddRoute66(route66Options =>
        {
            route66Options.Source = new Uri(source);
            route66Options.RememberHandledMessages(Window);
        });
        var serviceProvider = services.BuildServiceProvider();
        var metrics = serviceProvider.GetRequiredService<Route66Metrics>();
        _skippedMessages ??= new MetricCollector<long>(serviceProvider.GetRequiredService<IMeterFactory>(), Route66Telemetry.MeterName, "route66.skipped_messages");

        return new ReceivedMessageProcessor(
            new Dictionary<string, Type> { [PlaceOrderType] = typeof(PlaceOrder) },
            new SystemTextJsonMessageSerializer(),
            serviceProvider.GetRequiredService<HandlerRunner>(),
            serviceProvider.GetRequiredService<IHandledMessageStore>(),
            _logger,
            metrics);
    }

    private void Deliver(ReceivedMessageProcessor application, string source = "https://late4dtrain.com/shop", string id = "order-message-1")
    {
        var envelope = new MessageEnvelope(
            id, source, PlaceOrderType, DateTimeOffset.UtcNow, "application/json",
            id, null, Encoding.UTF8.GetBytes("""{"OrderId":"4f7e1a52-2a6b-4bb7-9a83-0d0b8d1c2f10"}"""));
        try
        {
            _results.Add(application.ProcessAsync(envelope).GetAwaiter().GetResult());
        }
        catch (InvalidOperationException) when (_handled.Failed)
        {
            // The handler's failure; the broker would deliver the message again.
        }
    }

    public sealed record PlaceOrder(Guid OrderId) : ICommand;

    public sealed class Handled
    {
        public List<string> MessageIds { get; } = new();
        public int FailuresToGo { get; set; }
        public bool Failed { get; set; }
    }

    public sealed class PlaceOrderHandler : ICommandHandler<PlaceOrder>
    {
        private readonly Handled _handled;

        public PlaceOrderHandler(Handled handled)
        {
            _handled = handled;
        }

        public Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken cancellationToken = default)
        {
            if (_handled.FailuresToGo > 0)
            {
                _handled.FailuresToGo--;
                _handled.Failed = true;
                throw new InvalidOperationException("The till is closed.");
            }

            _handled.MessageIds.Add(context.MessageId);
            return Task.CompletedTask;
        }
    }
}
