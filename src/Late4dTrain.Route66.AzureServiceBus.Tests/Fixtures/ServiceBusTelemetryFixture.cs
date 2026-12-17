using System.Diagnostics;
using System.Diagnostics.Metrics;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Shouldly;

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

        send.Kind.ShouldBe(ActivityKind.Producer);
        send.GetTagItem("messaging.system").ShouldBe("servicebus");
        send.GetTagItem("messaging.operation.name").ShouldBe("send");
        send.GetTagItem("messaging.operation.type").ShouldBe("send");
        send.GetTagItem("messaging.destination.name").ShouldBe("make-dinner");
        send.GetTagItem("messaging.message.id").ShouldBe(sent.MessageId);
        send.GetTagItem("messaging.message.conversation_id").ShouldBe(sent.CorrelationId);
        send.GetTagItem("cloudevents.event_id").ShouldBe(sent.MessageId);
        send.GetTagItem("cloudevents.event_type").ShouldBe(typeof(MakeDinner).FullName);
        send.GetTagItem("cloudevents.event_source").ShouldBe("https://late4dtrain.com/route66-tests");
        send.GetTagItem("cloudevents.event_spec_version").ShouldBe("1.0");
        schedule.Kind.ShouldBe(ActivityKind.Producer);
        schedule.GetTagItem("messaging.operation.name").ShouldBe("schedule");
    }

    public void ThenTheSentMessageShouldCarryTheSendSpansTraceContext()
    {
        _queueSender.SentMessages.Single().ApplicationProperties
            .ShouldContainKeyAndValue("cloudEvents_traceparent", Span("send make-dinner").Id);
    }

    public void ThenTheSendsShouldBeCountedAndTimedPerOperation()
    {
        var sentMessages = new MetricCollector<long>(_senderMetrics!.Meter, "messaging.client.sent.messages");
        var durations = new MetricCollector<double>(_senderMetrics.Meter, "messaging.client.operation.duration");
        _commandTransport!.SendAsync(new MakeDinner(Guid.NewGuid())).GetAwaiter().GetResult();
        _queueSender.ScheduledMessagesAreGone = true;
        _commandTransport.ScheduleSendAsync(new MakeDinner(Guid.NewGuid()), DateTimeOffset.UtcNow.AddHours(1)).GetAwaiter().GetResult();

        sentMessages.GetMeasurementSnapshot().Select(measurement => (measurement.Value, measurement.Tags["messaging.operation.name"]))
            .ShouldBe(new (long, object?)[] { (1L, "send"), (1L, "schedule") });
        var measurements = durations.GetMeasurementSnapshot();
        measurements.Count().ShouldBe(2);
        foreach (var measurement in measurements)
        {
            measurement.Tags.ShouldContainKeyAndValue("messaging.system", "servicebus");
            measurement.Tags.ShouldContainKeyAndValue("messaging.operation.type", "send");
            measurement.Tags.ShouldContainKeyAndValue("messaging.destination.name", "make-dinner");
            measurement.Tags.ShouldNotContainKey("error.type");
        }
    }

    public void ThenTheProcessSpanShouldBeTheChildOfThePublishSpanForTheTopicAndSubscription()
    {
        var publish = Span("send dinner-events");
        var process = Span("process dinner-events");

        process.Kind.ShouldBe(ActivityKind.Consumer);
        process.ParentSpanId.ShouldBe(publish.SpanId);
        process.GetTagItem("messaging.system").ShouldBe("servicebus");
        process.GetTagItem("messaging.operation.name").ShouldBe("process");
        process.GetTagItem("messaging.destination.name").ShouldBe("dinner-events");
        process.GetTagItem("messaging.destination.subscription.name").ShouldBe("kitchen");
        var messageId = _topicSender.SentMessages.ShouldHaveSingleItem().MessageId;
        messageId.ShouldNotBeNullOrEmpty();
        publish.GetTagItem("messaging.message.id").ShouldBe(messageId);
        process.GetTagItem("messaging.message.id").ShouldBe(messageId);
        process.GetTagItem("messaging.servicebus.message.delivery_count").ShouldBe(1);
        Span("handle DinnerIsReady").ParentSpanId.ShouldBe(process.SpanId);
    }

    public void ThenTheProcessingShouldBeCountedAndTimedForTheSubscription()
    {
        var consumed = new MetricCollector<long>(MeterFactory, Route66Telemetry.MeterName, "messaging.client.consumed.messages");
        var durations = new MetricCollector<double>(MeterFactory, Route66Telemetry.MeterName, "messaging.process.duration");
        Deliver("dinner-events/Subscriptions/kitchen", AsReceived(_topicSender.SentMessages.Single()));

        consumed.GetMeasurementSnapshot().ShouldHaveSingleItem().Tags.ShouldContainKeyAndValue("messaging.destination.subscription.name", "kitchen");
        durations.GetMeasurementSnapshot().ShouldHaveSingleItem().Tags.ShouldNotContainKey("error.type");
    }

    public void ThenTheProcessSpanShouldBeTheAmbientSpansChildLinkedToTheSendSpan()
    {
        // The ambient span's trace, not the sender's: the sender's span is only linked.
        var send = Span("send make-dinner");
        var process = RecordedSpans.In(_ambientTraceId).Where(span => span.DisplayName == "process make-dinner").ShouldHaveSingleItem();

        process.ParentSpanId.ShouldBe(_ambientSpanId);
        process.Links.ShouldHaveSingleItem().Context.SpanId.ShouldBe(send.SpanId);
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
        process.Status.ShouldBe(ActivityStatusCode.Error);
        process.StatusDescription.ShouldBe(_receiver.DeadLetterDescription);
        process.GetTagItem("error.type").ShouldBe("route66.rejected");
        durations.GetMeasurementSnapshot().ShouldHaveSingleItem().Tags.ShouldContainKeyAndValue("error.type", "route66.rejected");
    }

    private IMeterFactory MeterFactory => _serviceProvider!.GetRequiredService<IMeterFactory>();

    private Activity Span(string name)
    {
        return RecordedSpans.In(_traceId).Where(span => span.DisplayName == name).ShouldHaveSingleItem();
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
