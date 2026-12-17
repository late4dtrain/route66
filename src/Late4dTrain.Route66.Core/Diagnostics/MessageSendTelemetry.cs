using System.Diagnostics;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Diagnostics;

// What a broker transport records for sending one message, following the OpenTelemetry semantic conventions for
// messaging: a producer span named "{operation} {destination}", and the messaging.client.sent.messages and
// messaging.client.operation.duration metrics. The span is current while the send runs, so the envelope created inside
// it carries its trace context.
public sealed class MessageSendTelemetry
{
    private readonly Route66Metrics _metrics;
    private readonly string _messagingSystem;
    private readonly string _operationName;
    private readonly string _destinationName;
    private readonly Activity? _activity;
    private string? _errorType;
    private int _messageCount = 1;

    private MessageSendTelemetry(Route66Metrics metrics, string messagingSystem, string operationName, string destinationName)
    {
        _metrics = metrics;
        _messagingSystem = messagingSystem;
        _operationName = operationName;
        _destinationName = destinationName;
        _activity = Route66Telemetry.ActivitySource.StartActivity($"{operationName} {destinationName}", ActivityKind.Producer);
        _activity?.SetTag(MessagingTags.System, messagingSystem);
        _activity?.SetTag(MessagingTags.OperationName, operationName);
        _activity?.SetTag(MessagingTags.OperationType, "send");
        _activity?.SetTag(MessagingTags.DestinationName, destinationName);
    }

    // Runs send inside the producer span and records the metrics, including a failure's error.type, whatever happens.
    // messagingSystem is OpenTelemetry's name for the broker, e.g. "servicebus" or "rabbitmq"; operationName its name for
    // the operation, e.g. "send", "publish" or "schedule".
    public static async Task<TResult> RecordAsync<TResult>(
        Route66Metrics metrics,
        string messagingSystem,
        string operationName,
        string destinationName,
        Func<MessageSendTelemetry, Task<TResult>> send)
    {
        var telemetry = new MessageSendTelemetry(metrics, messagingSystem, operationName, destinationName);
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            return await send(telemetry);
        }
        catch (Exception exception)
        {
            telemetry.Failed(exception);
            throw;
        }
        finally
        {
            telemetry.Finish(startedAt);
        }
    }

    public static async Task RecordAsync(
        Route66Metrics metrics,
        string messagingSystem,
        string operationName,
        string destinationName,
        Func<MessageSendTelemetry, Task> send)
    {
        await RecordAsync(metrics, messagingSystem, operationName, destinationName, async telemetry =>
        {
            await send(telemetry);
            return true;
        });
    }

    /// <summary>Count all messages included in one attempted broker operation.</summary>
    public void SetMessageCount(int count)
    {
        if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count));
        _messageCount = count;
        SetTag("messaging.batch.message_count", count);
    }

    // Describes the message on the span once its envelope exists.
    public void SetMessage(MessageEnvelope envelope)
    {
        if (_activity is null)
        {
            return;
        }

        _activity.SetTag(MessagingTags.MessageId, envelope.Id);
        _activity.SetTag(MessagingTags.ConversationId, envelope.CorrelationId);
        _activity.SetTag(MessagingTags.CloudEventId, envelope.Id);
        _activity.SetTag(MessagingTags.CloudEventSource, envelope.Source);
        _activity.SetTag(MessagingTags.CloudEventType, envelope.Type);
        _activity.SetTag(MessagingTags.CloudEventSpecVersion, MessageEnvelope.SpecVersion);
    }

    // For the broker's own attributes, such as messaging.rabbitmq.destination.routing_key.
    public void SetTag(string name, object? value)
    {
        _activity?.SetTag(name, value);
    }

    private void Failed(Exception exception)
    {
        _errorType = exception.GetType().FullName;
        if (_activity is not null)
        {
            _activity.SetTag(MessagingTags.ErrorType, _errorType);
            _activity.SetStatus(ActivityStatusCode.Error, exception.Message);
            _activity.AddException(exception);
        }
    }

    private void Finish(long startedAt)
    {
        _activity?.Dispose();

        var tags = new TagList
        {
            { MessagingTags.System, _messagingSystem },
            { MessagingTags.OperationName, _operationName },
            { MessagingTags.OperationType, "send" },
            { MessagingTags.DestinationName, _destinationName }
        };
        if (_errorType is not null)
        {
            tags.Add(MessagingTags.ErrorType, _errorType);
        }

        _metrics.SentMessages.TryAdd(_messageCount, tags);
        _metrics.OperationDuration.TryRecord(Durations.SecondsSince(startedAt), tags);
    }
}
