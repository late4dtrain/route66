using System.Diagnostics;
using Late4dTrain.Route66.Logging;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.Diagnostics;

// Observes one message's handling, whichever transport it came by:
// - a "handle {type}" span, the child of whatever span is current (a received message's process span, or the sender's
//   span for a direct message);
// - the message's logging scope, and Debug logs when its handlers start and finish;
// - the route66.handler.duration metric, with error.type when a handler throws.
// A handler's exception isn't logged here: it goes on to whoever sent or received the message, which logs it if it can't
// pass it on.
internal sealed class MessageHandlingTelemetry : IDisposable
{
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;
    private readonly Type _messageType;
    private readonly string _messageKind;
    private readonly MessageMetadata _metadata;
    private readonly Activity? _activity;
    private readonly IDisposable? _scope;
    private readonly long _startedAt;
    private string? _errorType;

    public MessageHandlingTelemetry(ILogger logger, Route66Metrics metrics, Type messageType, string messageKind, MessageMetadata metadata)
    {
        _logger = logger;
        _metrics = metrics;
        _messageType = messageType;
        _messageKind = messageKind;
        _metadata = metadata;

        // Started before the logging scope, so that logs written while the handlers run carry the span's IDs.
        _activity = Route66Telemetry.ActivitySource.StartActivity($"handle {messageType.Name}", ActivityKind.Internal);
        if (_activity is not null)
        {
            _activity.SetTag(MessagingTags.Route66MessageType, messageType.FullName);
            _activity.SetTag(MessagingTags.Route66MessageKind, messageKind);
            _activity.SetTag(MessagingTags.Route66MessageId, metadata.MessageId);
            _activity.SetTag(MessagingTags.Route66CorrelationId, metadata.CorrelationId);
            _activity.SetTag(MessagingTags.Route66CausationId, metadata.CausationId);
        }

        _scope = logger.BeginScope(new MessageLogScope(messageType, metadata));
        _startedAt = Stopwatch.GetTimestamp();
        CoreLog.HandlingMessage(logger, messageType.FullName, metadata.MessageId);
    }

    public void Handled()
    {
        CoreLog.MessageHandled(_logger, _messageType.FullName, _metadata.MessageId, Durations.SecondsSince(_startedAt) * 1000);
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

    public void Dispose()
    {
        var tags = new TagList
        {
            { MessagingTags.Route66MessageType, _messageType.FullName },
            { MessagingTags.Route66MessageKind, _messageKind }
        };
        if (_errorType is not null)
        {
            tags.Add(MessagingTags.ErrorType, _errorType);
        }

        _metrics.HandlerDuration.TryRecord(Durations.SecondsSince(_startedAt), tags);
        try { _scope?.Dispose(); }
        finally { _activity?.Dispose(); }
    }
}
