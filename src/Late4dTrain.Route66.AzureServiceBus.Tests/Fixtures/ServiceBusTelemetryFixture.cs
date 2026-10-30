using System.Diagnostics;
using System.Diagnostics.Metrics;
using Azure.Messaging.ServiceBus;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

public class ServiceBusTelemetryFixture
{
    // Well-formed but fake. The receive loops are handed messages directly, so nothing reaches the network.
    private const string ConnectionString =
        "Endpoint=sb://route66-tests.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=cm91dGU2Ng==";

    private static readonly MessageEnvelopeFactory EnvelopeFactory = new(new Uri("https://late4dtrain.com/route66-tests"));

    private readonly RecordingServiceBusSender _queueSender = new("make-dinner");
    private readonly RecordingServiceBusSender _topicSender = new("dinner-events");
    private readonly RecordingServiceBusReceiver _receiver = new();
    private ServiceProvider? _serviceProvider;
    private Route66Metrics? _senderMetrics;
    private ServiceBusCommandTransport? _commandTransport;
    private ServiceBusEventTransport? _eventTransport;
    private ActivityTraceId _traceId;
    private ActivityTraceId _ambientTraceId;
    private ActivitySpanId _ambientSpanId;

    public void GivenTransportsThatRecordTheirMetrics()
    {
        _senderMetrics = new Route66Metrics(new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());
        var serializer = new SystemTextJsonMessageSerializer();
        _commandTransport = new ServiceBusCommandTransport(_queueSender, EnvelopeFactory, serializer, metrics: _senderMetrics);
        _eventTransport = new ServiceBusEventTransport(_topicSender, EnvelopeFactory, serializer, metrics: _senderMetrics);
    }

    public void GivenAnApplicationThatReceivesFromAQueueAndASubscription()
    {
        var services = new ServiceCollection();
        services.AddMetrics();
        services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        services.AddRoute66(route66Options => route66Options.UseAzureServiceBus(ConnectionString, serviceBus =>
        {
            serviceBus.Receive<MakeDinner>().From("make-dinner");
            serviceBus.Receive<DinnerIsReady>().From("dinner-events", "kitchen");
        }));
        _serviceProvider = services.BuildServiceProvider();
    }

    public void WhenMakeDinnerIsSentAndScheduledWithinATrace()
    {
        using var testSpan = RecordedSpans.BeginTrace();
        _traceId = testSpan.TraceId;
        _commandTransport!.SendAsync(new MakeDinner(Guid.NewGuid())).GetAwaiter().GetResult();
        _commandTransport.ScheduleSendAsync(new MakeDinner(Guid.NewGuid()), DateTimeOffset.UtcNow.AddHours(1)).GetAwaiter().GetResult();
    }

    public void WhenDinnerIsReadyPublishedWithinATraceArrivesOnTheSubscription()
    {
        using (var testSpan = RecordedSpans.BeginTrace())
        {
            _traceId = testSpan.TraceId;
            _eventTransport!.PublishAsync(new DinnerIsReady(Guid.NewGuid())).GetAwaiter().GetResult();
        }

        // Outside any span, as a processor without tracing of its own calls the receive loop.
        Deliver("dinner-events/Subscriptions/kitchen", AsReceived(_topicSender.SentMessages.Single()));
    }

    public void WhenMakeDinnerSentWithinATraceArrivesInsideAnotherSpan()
    {
        using (var testSpan = RecordedSpans.BeginTrace())
        {
            _traceId = testSpan.TraceId;
            _commandTransport!.SendAsync(new MakeDinner(Guid.NewGuid())).GetAwaiter().GetResult();
        }

        // As when the Service Bus client's own tracing has a span open around the receive loop.
        using var ambientSpan = new Activity("servicebus-client").SetIdFormat(ActivityIdFormat.W3C).Start();
        _ambientTraceId = ambientSpan.TraceId;
        _ambientSpanId = ambientSpan.SpanId;
        Deliver("make-dinner", AsReceived(_queueSender.SentMessages.Single()));
    }

    public void WhenAMessageThatIsntACloudEventArrives()
    {
        Deliver("make-dinner", ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.FromString("{}"), messageId: "plain-message"));
    }

    public void ThenEachSendShouldBeAProducerSpanFollowingTheMessagingConventions()
    {
        var sent = _queueSender.SentMessages.Single();
        var send = Span("send make-dinner");
        var schedule = Span("schedule make-dinner");

        send.Kind.Should().Be(ActivityKind.Producer);
        send.TagObjects.Should().Contain(new Dictionary<string, object?>
        {
            ["messaging.system"] = "servicebus",
            ["messaging.operation.name"] = "send",
            ["messaging.operation.type"] = "send",
            ["messaging.destination.name"] = "make-dinner",
            ["messaging.message.id"] = sent.MessageId,
            ["messaging.message.conversation_id"] = sent.CorrelationId,
            ["cloudevents.event_id"] = sent.MessageId,
            ["cloudevents.event_type"] = typeof(MakeDinner).FullName,
            ["cloudevents.event_source"] = "https://late4dtrain.com/route66-tests",
            ["cloudevents.event_spec_version"] = "1.0"
        });
        schedule.Kind.Should().Be(ActivityKind.Producer);
        schedule.GetTagItem("messaging.operation.name").Should().Be("schedule");
    }

    public void ThenTheSentMessageShouldCarryTheSendSpansTraceContext()
    {
        _queueSender.SentMessages.Single().ApplicationProperties
            .Should().Contain("cloudEvents_traceparent", Span("send make-dinner").Id);
    }

    public void ThenTheSendsShouldBeCountedAndTimedPerOperation()
    {
        var sentMessages = new MetricCollector<long>(_senderMetrics!.Meter, "messaging.client.sent.messages");
        var durations = new MetricCollector<double>(_senderMetrics.Meter, "messaging.client.operation.duration");
        _commandTransport!.SendAsync(new MakeDinner(Guid.NewGuid())).GetAwaiter().GetResult();
        _queueSender.ScheduledMessagesAreGone = true;
        _commandTransport.ScheduleSendAsync(new MakeDinner(Guid.NewGuid()), DateTimeOffset.UtcNow.AddHours(1)).GetAwaiter().GetResult();

        sentMessages.GetMeasurementSnapshot().Select(measurement => (measurement.Value, measurement.Tags["messaging.operation.name"]))
            .Should().Equal((1L, "send"), (1L, "schedule"));
        durations.GetMeasurementSnapshot().Should().HaveCount(2).And.AllSatisfy(measurement => measurement.Tags.Should().Contain(new Dictionary<string, object?>
        {
            ["messaging.system"] = "servicebus",
            ["messaging.operation.type"] = "send",
            ["messaging.destination.name"] = "make-dinner"
        }).And.NotContainKey("error.type"));
    }

    public void ThenTheProcessSpanShouldBeTheChildOfThePublishSpanForTheTopicAndSubscription()
    {
        var publish = Span("send dinner-events");
        var process = Span("process dinner-events");

        process.Kind.Should().Be(ActivityKind.Consumer);
        process.ParentSpanId.Should().Be(publish.SpanId);
        process.TagObjects.Should().Contain(new Dictionary<string, object?>
        {
            ["messaging.system"] = "servicebus",
            ["messaging.operation.name"] = "process",
            ["messaging.destination.name"] = "dinner-events",
            ["messaging.destination.subscription.name"] = "kitchen",
            ["messaging.message.id"] = publish.GetTagItem("messaging.message.id"),
            ["messaging.servicebus.message.delivery_count"] = 1
        });
        Span("handle DinnerIsReady").ParentSpanId.Should().Be(process.SpanId);
    }

    public void ThenTheProcessingShouldBeCountedAndTimedForTheSubscription()
    {
        var consumed = new MetricCollector<long>(MeterFactory, Route66Telemetry.MeterName, "messaging.client.consumed.messages");
        var durations = new MetricCollector<double>(MeterFactory, Route66Telemetry.MeterName, "messaging.process.duration");
        Deliver("dinner-events/Subscriptions/kitchen", AsReceived(_topicSender.SentMessages.Single()));

        consumed.GetMeasurementSnapshot().Should().ContainSingle().Which.Tags.Should().Contain("messaging.destination.subscription.name", "kitchen");
        durations.GetMeasurementSnapshot().Should().ContainSingle().Which.Tags.Should().NotContainKey("error.type");
    }

    public void ThenTheProcessSpanShouldBeTheAmbientSpansChildLinkedToTheSendSpan()
    {
        // The ambient span's trace, not the sender's: the sender's span is only linked.
        var send = Span("send make-dinner");
        var process = RecordedSpans.In(_ambientTraceId).Should().ContainSingle(span => span.DisplayName == "process make-dinner").Subject;

        process.ParentSpanId.Should().Be(_ambientSpanId);
        process.Links.Should().ContainSingle().Which.Context.SpanId.Should().Be(send.SpanId);
    }

    public void ThenTheRejectionShouldBeAnErrorOnTheProcessSpanAndTheMetric()
    {
        var durations = new MetricCollector<double>(MeterFactory, Route66Telemetry.MeterName, "messaging.process.duration");
        using (var testSpan = RecordedSpans.BeginTrace())
        {
            _traceId = testSpan.TraceId;
            WhenAMessageThatIsntACloudEventArrives();
        }

        var process = Span("process make-dinner");
        process.Status.Should().Be(ActivityStatusCode.Error);
        process.StatusDescription.Should().Be(_receiver.DeadLetterDescription);
        process.GetTagItem("error.type").Should().Be("route66.rejected");
        durations.GetMeasurementSnapshot().Should().ContainSingle().Which.Tags.Should().Contain("error.type", "route66.rejected");
    }

    private IMeterFactory MeterFactory => _serviceProvider!.GetRequiredService<IMeterFactory>();

    private Activity Span(string name)
    {
        return RecordedSpans.In(_traceId).Should().ContainSingle(span => span.DisplayName == name).Subject;
    }

    private void Deliver(string entityPath, ServiceBusReceivedMessage message)
    {
        var receiveLoop = _serviceProvider!.GetServices<ServiceBusReceiveLoop>().Single(loop => loop.EntityPath == entityPath);

        receiveLoop.HandleAsync(new ProcessMessageEventArgs(message, _receiver, CancellationToken.None)).GetAwaiter().GetResult();
    }

    private static ServiceBusReceivedMessage AsReceived(ServiceBusMessage sent)
    {
        return ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: sent.Body,
            messageId: sent.MessageId,
            correlationId: sent.CorrelationId,
            contentType: sent.ContentType,
            properties: sent.ApplicationProperties,
            deliveryCount: 1);
    }

    public sealed record MakeDinner(Guid DinnerId) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        public Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}
