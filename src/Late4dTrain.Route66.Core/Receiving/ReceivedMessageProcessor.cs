using System.Collections.Concurrent;
using System.Reflection;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Logging;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Recoverability;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.Receiving;

// The transport-independent half of receiving: turns a CloudEvent read from a broker back into a message and runs its
// handlers, with the message's own id, correlation id and causation id. The broker half reads the envelope and settles
// the message by the result. With an IHandledMessageStore, a message this application has already handled is skipped, and
// settled as handled. A query is answered: its result, or the failure if its handler throws, comes back as the result's
// Answer, for the broker half to send to the application that asked. Queries are never skipped: a query delivered again
// is answered again.
public class ReceivedMessageProcessor
{
    private const string AlreadyHandled = "already_handled";

    private static readonly ConcurrentDictionary<Type, Func<ReceivedMessageProcessor, object, MessageEnvelope, CancellationToken, Task<MessageEnvelope>>> AnswerersByType = new();

    private readonly IReadOnlyDictionary<string, Type> _messageTypes;
    private readonly EventEndpoint? _endpoint;
    public string? Endpoint => _endpoint?.Name;
    public QueryReplyPolicy? Replies { get; init; }
    private readonly HashSet<Type> _requiredEventTypes;
    private readonly IMessageSerializer _serializer;
    private readonly HandlerRunner _handlerRunner;
    private readonly IHandledMessageStore? _handledMessages;
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;
    private readonly MessageEnvelopeFactory _answerFactory;

    // messageTypes maps each type name accepted here to its .NET type. answerFactory creates the answers to queries, as
    // this application; without it, they name the entry assembly as their source.
    public ReceivedMessageProcessor(
        IReadOnlyDictionary<string, Type> messageTypes,
        IMessageSerializer serializer,
        HandlerRunner handlerRunner,
        IHandledMessageStore? handledMessages = null,
        ILogger<ReceivedMessageProcessor>? logger = null,
        Route66Metrics? metrics = null,
        MessageEnvelopeFactory? answerFactory = null)
        : this(messageTypes, serializer, handlerRunner, handledMessages, logger, metrics, answerFactory, Array.Empty<Type>())
    {
    }

    /// <summary>Require handlers for the selected event contracts on this receiver only.</summary>
    /// <remarks>Strict receivers snapshot the wire names using the supplied Dictionary's comparer
    /// or ordinal matching for other maps.</remarks>
    public ReceivedMessageProcessor(
        IReadOnlyDictionary<string, Type> messageTypes,
        IMessageSerializer serializer,
        HandlerRunner handlerRunner,
        IHandledMessageStore? handledMessages,
        ILogger<ReceivedMessageProcessor>? logger,
        Route66Metrics? metrics,
        MessageEnvelopeFactory? answerFactory,
        IEnumerable<Type> requiredEventTypes)
        : this(messageTypes, serializer, handlerRunner, handledMessages, logger, metrics, answerFactory, requiredEventTypes, null)
    {
    }

    public ReceivedMessageProcessor(IReadOnlyDictionary<string, Type> messageTypes, IMessageSerializer serializer,
        HandlerRunner handlerRunner, IHandledMessageStore? handledMessages, ILogger<ReceivedMessageProcessor>? logger,
        Route66Metrics? metrics, MessageEnvelopeFactory? answerFactory, IEnumerable<Type> requiredEventTypes, EventEndpoint? endpoint)
    {
        _endpoint = endpoint;
        _requiredEventTypes = new HashSet<Type>(requiredEventTypes);
        // Keep the mapping and the strict policy together. A later edit to a shared map must
        // never turn a required event into an optional one after validation.
        _messageTypes = endpoint is not null ? endpoint.Bind(messageTypes) : _requiredEventTypes.Count == 0
            ? messageTypes
            : new Dictionary<string, Type>(messageTypes, (messageTypes as Dictionary<string, Type>)?.Comparer ?? StringComparer.Ordinal);
        foreach (var contract in _requiredEventTypes)
        {
            ReceivableMessages.EnsureEvent(contract);
            if (!_messageTypes.Values.Contains(contract))
            {
                throw new ArgumentException($"Required event {contract.FullName} is not received here.", nameof(requiredEventTypes));
            }
        }

        _serializer = serializer;
        _handlerRunner = handlerRunner;
        _handledMessages = handledMessages;
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _metrics = metrics ?? Route66Metrics.Shared;
        _answerFactory = answerFactory ?? new MessageEnvelopeFactory(new Uri(
            Uri.EscapeDataString(Assembly.GetEntryAssembly()?.GetName().Name ?? AppDomain.CurrentDomain.FriendlyName), UriKind.Relative));
    }

    /// <summary>Check availability on the final provider without activating any handler.</summary>
    public void ValidateHandlers(string endpoint)
    {
        if (_requiredEventTypes.Count != 0)
        {
            _handlerRunner.ValidateHandlers(_requiredEventTypes, endpoint, Endpoint);
        }
    }

    internal bool RequiresHandler(Type contract) => _requiredEventTypes.Contains(contract);

    /// <summary>Check the reply policy before dispatching queries and unknown contracts that can produce failure replies.</summary>
    public bool RequiresReplyValidation(MessageEnvelope envelope) =>
        Replies is not null && _endpoint is null &&
        (!_messageTypes.TryGetValue(envelope.Type, out var type) || QueryTypes.TryGetResultType(type, out _));

    // Local handler retries finish before settlement. Permanent failures reject the delivery.
    // Ordinary command/event errors escape for broker redelivery and queries receive failure replies.
    public Task<ReceiveResult> ProcessAsync(MessageEnvelope envelope, CancellationToken cancellationToken = default)
        => ProcessCoreAsync(envelope, canDefer: false, requireEventHandler: false, cancellationToken);

    public bool IsRecoverable(MessageEnvelope envelope) =>
        HasValidIdentity(envelope) && _messageTypes.TryGetValue(envelope.Type, out var contract) && !QueryTypes.TryGetResultType(contract, out _) &&
        (_endpoint?.Contract(contract)?.Accepts(envelope) ?? true) && AcceptsMedia(envelope, _endpoint?.Contract(contract));

    private static bool HasValidIdentity(MessageEnvelope envelope) =>
        DeliveryIdentity.IsUnicode(envelope.Id) && DeliveryIdentity.IsUnicode(envelope.Source ?? string.Empty);

    private bool AcceptsMedia(MessageEnvelope envelope, EventContract? contract) =>
        contract?.AcceptsMedia(envelope.DataContentType) ?? IsSameMediaType(envelope.DataContentType, _serializer.ContentType);

    /// <summary>Keep only approved extension fields when saving the original delivery for later replay.</summary>
    public MessageEnvelope ForStorage(MessageEnvelope message)
    {
        if (message.Event.Extensions.Count == 0) return message;
        var contract = _messageTypes.TryGetValue(message.Type, out var type) ? _endpoint?.Contract(type) : null;
        var approved = contract?.Approved(message.Event) ?? message.Event.Select(Array.Empty<string>());
        return new MessageEnvelope(message.Id, message.Source, message.Type, message.Time, message.DataContentType,
            message.CorrelationId, message.CausationId, message.Data, message.TraceParent, message.TraceState)
        { Event = approved, UsedNativeMessageId = message.UsedNativeMessageId };
    }

    /// <summary>Expose exhausted transient handler failures for a broker handoff. Queries retain their normal replies.</summary>
    public Task<ReceiveResult> ProcessWithDeferralAsync(MessageEnvelope envelope, CancellationToken cancellationToken = default)
        => ProcessCoreAsync(envelope, canDefer: true, requireEventHandler: false, cancellationToken);

    /// <summary>Replay a saved command or event. Require a subscriber or a confirmed duplicate before retiring an event.</summary>
    public Task<ReceiveResult> ReplayAsync(MessageEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (!IsRecoverable(envelope))
            throw new InvalidOperationException("Only a registered command or event can be replayed.");
        return ReplayCoreAsync(envelope, cancellationToken);
    }

    // Preserve synchronous argument validation while keeping the span alive across asynchronous dispatch.
    private async Task<ReceiveResult> ReplayCoreAsync(MessageEnvelope envelope, CancellationToken cancellationToken)
    {
        using var activity = MessageProcessTelemetry.StartReplay(envelope);
        return await ProcessCoreAsync(envelope, canDefer: true, requireEventHandler: true, cancellationToken);
    }

    private async Task<ReceiveResult> ProcessCoreAsync(MessageEnvelope envelope, bool canDefer, bool requireEventHandler,
        CancellationToken cancellationToken)
    {
        if (!_messageTypes.TryGetValue(envelope.Type, out var messageType))
        {
            if (_endpoint is not null) return ReceiveResult.Rejected("Unknown event contract.");
            // It may be a query sent to the wrong queue, whose sender is waiting for an answer.
            return await RejectAsync(envelope, $"No message type is received here under the name \"{envelope.Type}\".", isQuery: true, cancellationToken);
        }

        var isQuery = QueryTypes.TryGetResultType(messageType, out _);
        var contract = _endpoint?.Contract(messageType);
        if (!HasValidIdentity(envelope) || contract?.Accepts(envelope) == false)
            return ReceiveResult.Rejected("Invalid event identity or schema.");
        if (!AcceptsMedia(envelope, contract))
        {
            if (_endpoint is not null) return ReceiveResult.Rejected("Unsupported event content type.");
            return await RejectAsync(envelope, $"The content type \"{envelope.DataContentType}\" can't be read here; expected \"{_serializer.ContentType}\".", isQuery, cancellationToken);
        }

        if (isQuery)
        {
            object query;
            try
            {
                query = await DeserializeAsync(envelope, messageType, cancellationToken);
            }
            catch (DeadLetterMessageException exception)
            {
                return await RejectAsync(envelope, exception.Message, isQuery: true, cancellationToken);
            }

            return await AnswerAsync(query, messageType, envelope, cancellationToken);
        }

        var delivery = new BrokerDelivery(this, envelope, messageType, cancellationToken, canDefer, requireEventHandler, contract);
        cancellationToken.ThrowIfCancellationRequested();
        var filter = contract?.EvaluateFilter(delivery.Metadata, cancellationToken) ?? EventContract.FilterResult.Include;
        if (filter != EventContract.FilterResult.Include)
        {
            await _handlerRunner.RecoverFilteredAsync(delivery);
            cancellationToken.ThrowIfCancellationRequested();
            if (filter == EventContract.FilterResult.Failed)
                return delivery.ConfirmedDuplicate ? ReceiveResult.Handled : ReceiveResult.Rejected("Event filtering failed.");
            if (requireEventHandler && delivery.ConfirmedDuplicate) return ReceiveResult.Handled;
            _metrics.RecordSkipped(messageType, "filtered");
            return ReceiveResult.Filtered;
        }
        try
        {
            await _handlerRunner.RunAsync(delivery);
        }
        catch (Exception exception) when (exception is DeadLetterMessageException or RejectedHandlerException)
        {
            return ReceiveResult.Rejected(exception.Message);
        }
        catch (Exception exception) when (canDefer && ReferenceEquals(delivery.HandlerFailure, exception)
            && exception is not (OperationCanceledException or RequiredHandlerUnavailableException))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new RetryableDeliveryException(exception);
        }

        if (delivery.IsUnhandled)
        {
            _metrics.UnhandledEvents.Add(1, new KeyValuePair<string, object?>(MessagingTags.Route66MessageType, messageType.FullName));
        }
        if (delivery.ShouldRemember)
        {
            await RememberAsync(delivery.Metadata, messageType, cancellationToken);
        }

        return ReceiveResult.Handled;
    }

    internal async Task<object> DeserializeAsync(MessageEnvelope envelope, Type messageType, CancellationToken token)
    {
        object message;
        try
        {
            var contract = _endpoint?.Contract(messageType);
            var data = contract?.Upgrade(envelope, token) ?? envelope.Data;
            token.ThrowIfCancellationRequested();
            message = await _serializer.DeserializeAsync(data, messageType, token);
            if (_endpoint is not null && (!messageType.IsInstanceOfType(message) || contract?.Valid(message, token) == false))
                throw new FormatException();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            if (_endpoint is not null)
                throw new DeadLetterMessageException("Event conversion or validation failed.");
            throw new DeadLetterMessageException($"The data couldn't be read as {messageType.FullName}: {exception.Message}", exception);
        }

        token.ThrowIfCancellationRequested();
        if (!messageType.IsInstanceOfType(message))
        {
            var actualType = message?.GetType().FullName ?? "null";
            throw new DeadLetterMessageException($"The data couldn't be read as {messageType.FullName}: the serializer returned {actualType}.");
        }

        return message;
    }

    // A query's handler runs like any other, in the query's conversation; whatever it throws goes back as the answer.
    private async Task<ReceiveResult> AnswerAsync(object query, Type queryType, MessageEnvelope envelope, CancellationToken cancellationToken)
    {
        try
        {
            var answer = AnswerersByType.GetOrAdd(queryType, CreateAnswerer);

            return ReceiveResult.Answered(await answer(this, query, envelope, cancellationToken));
        }
        catch (Exception exception) when (exception is (DeadLetterMessageException or RejectedHandlerException) && !cancellationToken.IsCancellationRequested)
        {
            var failure = exception is RejectedHandlerException ? exception.InnerException! : exception;
            CoreLog.QueryAnswerFailed(_logger, failure, queryType.FullName, envelope.Id);
            return await RejectAsync(envelope, failure.Message, isQuery: true, cancellationToken, failure);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            CoreLog.QueryAnswerFailed(_logger, exception, queryType.FullName, envelope.Id);
            var failure = Replies?.PublicFailure(exception);
            var failedAnswer = await _answerFactory.CreateFailedAnswerAsync(envelope,
                failure?.ErrorType ?? exception.GetType().FullName ?? exception.GetType().Name,
                failure?.Message ?? exception.Message, _serializer, cancellationToken);

            return ReceiveResult.Answered(failedAnswer);
        }
    }

    private async Task<ReceiveResult> RejectAsync(MessageEnvelope envelope, string reason, bool isQuery,
        CancellationToken cancellationToken, Exception? failure = null)
    {
        if (!isQuery)
        {
            return ReceiveResult.Rejected(reason);
        }

        var mapped = Replies?.PublicFailure(failure);
        var errorType = mapped?.ErrorType ?? failure?.GetType().FullName ?? failure?.GetType().Name ?? QueryAnswers.RejectedErrorType;
        reason = mapped?.Message ?? reason;
        try
        {
            var answer = await _answerFactory.CreateFailedAnswerAsync(envelope, errorType, reason, _serializer, cancellationToken);
            return ReceiveResult.Rejected(reason, answer);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            CoreLog.RejectionReplyCreationFailed(_logger, exception, envelope.Id);
            return ReceiveResult.Rejected(reason);
        }
    }

    private static Func<ReceivedMessageProcessor, object, MessageEnvelope, CancellationToken, Task<MessageEnvelope>> CreateAnswerer(Type queryType)
    {
        QueryTypes.TryGetResultType(queryType, out var resultType);

        return (Func<ReceivedMessageProcessor, object, MessageEnvelope, CancellationToken, Task<MessageEnvelope>>)typeof(ReceivedMessageProcessor)
            .GetMethod(nameof(Answer), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(queryType, resultType)
            .CreateDelegate(typeof(Func<ReceivedMessageProcessor, object, MessageEnvelope, CancellationToken, Task<MessageEnvelope>>));
    }

    private static async Task<MessageEnvelope> Answer<TQuery, TResult>(
        ReceivedMessageProcessor processor,
        object query,
        MessageEnvelope envelope,
        CancellationToken cancellationToken)
        where TQuery : IQuery<TResult>
    {
        var metadata = new MessageMetadata(envelope);
        var result = await processor._handlerRunner.RunQueryHandlerAsync<TQuery, TResult>((TQuery)query, metadata, cancellationToken);

        return await processor._answerFactory.CreateAnswerAsync(envelope, result, processor._serializer, cancellationToken);
    }

    internal bool HasCache => _handledMessages is not null;

    // A store that can't be reached doesn't stop messages being handled: the message is handled, as it would be without one.
    internal async Task<bool> WasHandledAsync(MessageMetadata metadata, Type messageType, CancellationToken cancellationToken)
    {
        if (_handledMessages is null)
        {
            return false;
        }

        try
        {
            if (!await _handledMessages.WasHandledAsync(metadata.Identity.HandledKey, cancellationToken))
            {
                return false;
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            CoreLog.HandledMessageCheckFailed(_logger, exception, messageType.FullName, metadata.MessageId);
            return false;
        }

        CoreLog.MessageAlreadyHandled(_logger, messageType.FullName, metadata.MessageId);
        _metrics.RecordSkipped(messageType, AlreadyHandled);
        return true;
    }

    // The handlers have succeeded, so the message is settled as handled whether or not it could be remembered.
    private async Task RememberAsync(MessageMetadata metadata, Type messageType, CancellationToken cancellationToken)
    {
        if (_handledMessages is null)
        {
            return;
        }

        try
        {
            await _handledMessages.RememberAsync(metadata.Identity.HandledKey, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            CoreLog.HandledMessageNotRemembered(_logger, exception, messageType.FullName, metadata.MessageId);
        }
    }

    // "application/json; charset=utf-8" is still application/json. A message without a content type is assumed to match.
    private static bool IsSameMediaType(string contentType, string expectedContentType)
    {
        if (string.IsNullOrEmpty(contentType) || string.Equals(contentType, expectedContentType, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var mediaType = contentType.Split(';')[0].Trim();
        var expectedMediaType = expectedContentType.Split(';')[0].Trim();

        return string.Equals(mediaType, expectedMediaType, StringComparison.OrdinalIgnoreCase);
    }
}
