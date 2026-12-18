using System.Diagnostics;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Diagnostics;

// What a broker transport records for processing one received message, following the OpenTelemetry semantic conventions
// for messaging: a consumer span named "process {destination}", the messaging.client.consumed.messages metric when the
// message arrives and messaging.process.duration when processing ends. Dispose it once the message is settled.
//
// The span joins the sender's trace through the message's CloudEvents traceparent. Run outside any other span, it is the
// sender's span's child. Run inside one, such as a span the broker's client library started, it is that span's child
// instead, with a link to the sender's.
public sealed class MessageProcessTelemetry : IDisposable
{
    // The error.type of a message rejected because it can never be handled.
    public const string RejectedErrorType = "route66.rejected";

    private readonly Route66Metrics _metrics;
    private readonly string _system;
    private readonly TagList _tags;
    private readonly Activity? _activity;
    private readonly long _startedAt;
    private string? _errorType;

    private MessageProcessTelemetry(Route66Metrics metrics, string system, TagList tags, Activity? activity)
    {
        _metrics = metrics;
        _system = system;
        _tags = tags;
        _activity = activity;
        _startedAt = Stopwatch.GetTimestamp();
    }

    // envelope is null when the message couldn't be read as a CloudEvent. subscriptionName is for brokers that have
    // subscriptions, such as Service Bus topics.
    public static MessageProcessTelemetry Start(
        Route66Metrics metrics,
        string messagingSystem,
        string destinationName,
        string? subscriptionName,
        MessageEnvelope? envelope)
    {
        var tags = new TagList
        {
            { MessagingTags.System, messagingSystem },
            { MessagingTags.OperationName, "process" },
            { MessagingTags.OperationType, "process" },
            { MessagingTags.DestinationName, destinationName }
        };
        if (subscriptionName is not null)
        {
            tags.Add(MessagingTags.SubscriptionName, subscriptionName);
        }

        metrics.ConsumedMessages.TryAdd(1, tags);

        return new MessageProcessTelemetry(metrics, messagingSystem, tags, StartActivity(destinationName, tags, envelope));
    }

    // For the broker's own attributes, such as messaging.servicebus.message.delivery_count.
    public void SetTag(string name, object? value)
    {
        _activity?.SetTag(name, value);
    }

    public void Rejected(string reason)
    {
        _errorType = RejectedErrorType;
        _activity?.SetTag(MessagingTags.ErrorType, _errorType);
        _activity?.SetStatus(ActivityStatusCode.Error, reason);
    }

    public void Failed(Exception exception)
    {
        _errorType = exception.GetType().FullName;
        if (_activity is not null)
        {
            _activity.SetTag(MessagingTags.ErrorType, _errorType);
            _activity.SetStatus(ActivityStatusCode.Error, exception.Message);
            _activity.AddException(exception);
        }
    }

    /// <summary>
    /// Observe one local settlement call. Use the configured queue or subscription for endpoint.
    /// A failed call may have reached the broker, so never attempt a second settlement here.
    /// </summary>
    public async ValueTask SettleAsync(string endpoint, string operation, Func<ValueTask> settle)
    {
        var result = _errorType switch
        {
            null => "handled",
            RejectedErrorType => "rejected",
            _ => "failed"
        };
        var outcome = "succeeded";
        try
        {
            await settle();
        }
        catch (Exception exception)
        {
            outcome = exception is OperationCanceledException ? "cancelled" : "failed";
            if (_errorType is not null)
            {
                _activity?.SetTag("route66.processing.error.type", _errorType);
            }

            Failed(exception);
            throw;
        }
        finally
        {
            _activity?.SetTag("route66.processing.result", result);
            _activity?.SetTag("route66.settlement.operation", operation);
            _activity?.SetTag("route66.settlement.outcome", outcome);
            // The process destination can include a producer-supplied routing key. The new counter
            // only needs bounded endpoint identities and a small set of results.
            _metrics.Settlements.TryAdd(1, new TagList
            {
                { MessagingTags.System, _system },
                { "route66.endpoint", endpoint },
                { "route66.processing.result", result },
                { "route66.settlement.operation", operation },
                { "route66.settlement.outcome", outcome }
            });
        }
    }

    public void Dispose()
    {
        _activity?.Dispose();

        var tags = _tags;
        if (_errorType is not null)
        {
            tags.Add(MessagingTags.ErrorType, _errorType);
        }

        _metrics.ProcessDuration.TryRecord(Durations.SecondsSince(_startedAt), tags);
    }

    internal static Activity? StartReplay(MessageEnvelope envelope)
    {
        var source = Route66Telemetry.ActivitySource;
        if (!source.HasListeners()) return null;
        var links = ActivityContext.TryParse(envelope.TraceParent, envelope.TraceState, isRemote: true, out var original)
            ? new[] { new ActivityLink(original) } : null;
        return source.StartActivity("replay", ActivityKind.Consumer, Activity.Current?.Context ?? default,
            new TagList { { MessagingTags.MessageId, envelope.Id }, { MessagingTags.CloudEventType, envelope.Type } }, links);
    }

    private static Activity? StartActivity(string destinationName, TagList tags, MessageEnvelope? envelope)
    {
        var source = Route66Telemetry.ActivitySource;
        if (!source.HasListeners())
        {
            return null;
        }

        var name = $"process {destinationName}";
        var activityTags = new List<KeyValuePair<string, object?>>(tags);
        if (envelope is not null)
        {
            activityTags.Add(new(MessagingTags.MessageId, envelope.Id));
            activityTags.Add(new(MessagingTags.ConversationId, envelope.CorrelationId));
            activityTags.Add(new(MessagingTags.CloudEventId, envelope.Id));
            activityTags.Add(new(MessagingTags.CloudEventSource, envelope.Source));
            activityTags.Add(new(MessagingTags.CloudEventType, envelope.Type));
            activityTags.Add(new(MessagingTags.CloudEventSpecVersion, MessageEnvelope.SpecVersion));
        }

        if (envelope?.TraceParent is null
            || !ActivityContext.TryParse(envelope.TraceParent, envelope.TraceState, isRemote: true, out var creationContext))
        {
            return source.StartActivity(name, ActivityKind.Consumer, default(ActivityContext), activityTags);
        }

        return Activity.Current is null
            ? source.StartActivity(name, ActivityKind.Consumer, creationContext, activityTags)
            : source.StartActivity(name, ActivityKind.Consumer, default(ActivityContext), activityTags, new[] { new ActivityLink(creationContext) });
    }
}
