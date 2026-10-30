using System.Diagnostics.Metrics;
using System.Text;
using FluentAssertions;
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
        _handled.Count.Should().Be(times);
    }

    public void ThenBothDeliveriesShouldBeSettledAsHandled()
    {
        _results.Should().HaveCount(2).And.AllSatisfy(result => result.IsHandled.Should().BeTrue());
    }

    public void ThenTheMessageShouldBeRememberedUnderTheApplicationsSourceForTheWindow()
    {
        var entry = _cache.Entries.Should().ContainSingle().Subject;

        entry.Key.Should().Be("route66:handled:https://late4dtrain.com/kitchen:order-message-1");
        entry.Value.Options.AbsoluteExpirationRelativeToNow.Should().Be(Window);
    }

    public void ThenTheSecondDeliveryShouldBeLoggedAndCountedAsSkipped()
    {
        var record = _logger.Collector.GetSnapshot().Should().ContainSingle(log => log.Id.Id == 1003).Subject;
        record.Level.Should().Be(LogLevel.Information);
        record.GetStructuredStateValue("MessageId").Should().Be("order-message-1");

        _skippedMessages!.GetMeasurementSnapshot().Should().ContainSingle()
            .Which.Tags.Should().Contain("route66.message.type", typeof(PlaceOrder).FullName).And.Contain("route66.skip_reason", "already_handled");
    }

    public void ThenTheFailuresToReachTheCacheShouldBeLoggedAsWarnings()
    {
        _logger.Collector.GetSnapshot().Where(log => log.Level == LogLevel.Warning).Select(log => log.Id.Id)
            .Should().Equal(1004, 1005, 1004, 1005);
    }

    public void ThenItShouldFailWith<TException>(string message) where TException : Exception
    {
        _action.Should().Throw<TException>().WithMessage(message);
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

    // The same delivery each time: a broker redelivers a message under the same ID.
    private void Deliver(ReceivedMessageProcessor application)
    {
        var envelope = new MessageEnvelope(
            "order-message-1", "https://late4dtrain.com/shop", PlaceOrderType, DateTimeOffset.UtcNow, "application/json",
            "order-message-1", null, Encoding.UTF8.GetBytes("""{"OrderId":"4f7e1a52-2a6b-4bb7-9a83-0d0b8d1c2f10"}"""));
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
        public int Count { get; set; }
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

            _handled.Count++;
            return Task.CompletedTask;
        }
    }
}
