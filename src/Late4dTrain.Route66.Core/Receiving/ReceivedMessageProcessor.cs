using System.Collections.Concurrent;
using System.Diagnostics;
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
    {
        _messageTypes = messageTypes;
        _serializer = serializer;
        _handlerRunner = handlerRunner;
        _handledMessages = handledMessages;
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _metrics = metrics ?? Route66Metrics.Shared;
        _answerFactory = answerFactory ?? new MessageEnvelopeFactory(new Uri(
            Uri.EscapeDataString(Assembly.GetEntryAssembly()?.GetName().Name ?? AppDomain.CurrentDomain.FriendlyName), UriKind.Relative));
    }

    // Local handler retries finish before settlement. Permanent failures reject the delivery.
    // Ordinary command/event errors escape for broker redelivery and queries receive failure replies.
    public async Task<ReceiveResult> ProcessAsync(MessageEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (!_messageTypes.TryGetValue(envelope.Type, out var messageType))
        {
            // It may be a query sent to the wrong queue, whose sender is waiting for an answer.
            return await RejectAsync(envelope, $"No message type is received here under the name \"{envelope.Type}\".", isQuery: true, cancellationToken);
        }

        var isQuery = QueryTypes.TryGetResultType(messageType, out _);
        if (!IsSameMediaType(envelope.DataContentType, _serializer.ContentType))
        {
            return await RejectAsync(envelope, $"The content type \"{envelope.DataContentType}\" can't be read here; expected \"{_serializer.ContentType}\".", isQuery, cancellationToken);
        }

        var metadata = isQuery ? null : new MessageMetadata(envelope);
        var mode = isQuery ? ReceiptMode.None : _handlerRunner.ReceiptsFor(messageType);
        var hasSaga = mode is ReceiptMode.InboxWithSaga or ReceiptMode.OutboxWithSaga;
        // Only the resolved handler list can distinguish saga-only deliveries from
        // mixed groups. Defer that check and reuse its result across local retries.
        Task<bool>? cacheRead = null;
        Func<Task<bool>>? checkSagaCache = null;
        if (metadata is not null && _handledMessages is not null)
        {
            if (mode == ReceiptMode.None)
            {
                cacheRead = WasHandledAsync(metadata, messageType, cancellationToken);
                if (await cacheRead)
                {
                    return ReceiveResult.Handled;
                }
            }
            else if (hasSaga)
            {
                checkSagaCache = () => cacheRead ??= WasHandledAsync(metadata, messageType, cancellationToken);
            }
        }

        // A saga duplicate only needs the envelope identity. Defer reading the
        // body until the receipt check and read once across handler retries.
        Task<object>? body = null;
        Task<object> ReadAsync() => body ??= DeserializeAsync(envelope, messageType, cancellationToken);
        if (metadata is null)
        {
            object query;
            try
            {
                query = await ReadAsync();
            }
            catch (DeadLetterMessageException exception)
            {
                return await RejectAsync(envelope, exception.Message, isQuery: true, cancellationToken);
            }

            return await AnswerAsync(query, messageType, envelope, cancellationToken);
        }

        try
        {
            if (!hasSaga)
            {
                await ReadAsync();
            }
            await _handlerRunner.RunAsync(messageType, ReadAsync, metadata, cancellationToken, checkSagaCache);
        }
        catch (Exception exception) when (exception is DeadLetterMessageException or RejectedHandlerException)
        {
            return ReceiveResult.Rejected(exception.Message);
        }

        if (cacheRead is not null && !await cacheRead)
        {
            await RememberAsync(metadata, messageType, cancellationToken);
        }

        return ReceiveResult.Handled;
    }

    private async Task<object> DeserializeAsync(MessageEnvelope envelope, Type messageType, CancellationToken token)
    {
        object message;
        try
        {
            message = await _serializer.DeserializeAsync(envelope.Data, messageType, token);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new DeadLetterMessageException($"The data couldn't be read as {messageType.FullName}: {exception.Message}", exception);
        }

        if (!messageType.IsInstanceOfType(message))
        {
            var actualType = message?.GetType().FullName ?? "null";
            throw new DeadLetterMessageException($"The data couldn't be read as {messageType.FullName}: the serializer returned {actualType}.");
        }

        // A serializer can finish after cancellation, even inside an active receipt reservation.
        token.ThrowIfCancellationRequested();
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
            return await RejectAsync(envelope, failure.Message, isQuery: true, cancellationToken,
                failure.GetType().FullName ?? failure.GetType().Name);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            CoreLog.QueryAnswerFailed(_logger, exception, queryType.FullName, envelope.Id);
            var failedAnswer = await _answerFactory.CreateFailedAnswerAsync(
                envelope, exception.GetType().FullName ?? exception.GetType().Name, exception.Message, _serializer, cancellationToken);

            return ReceiveResult.Answered(failedAnswer);
        }
    }

    private async Task<ReceiveResult> RejectAsync(MessageEnvelope envelope, string reason, bool isQuery,
        CancellationToken cancellationToken, string errorType = QueryAnswers.RejectedErrorType)
    {
        if (!isQuery)
        {
            return ReceiveResult.Rejected(reason);
        }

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

    // A store that can't be reached doesn't stop messages being handled: the message is handled, as it would be without one.
    private async Task<bool> WasHandledAsync(MessageMetadata metadata, Type messageType, CancellationToken cancellationToken)
    {
        if (_handledMessages is null)
        {
            return false;
        }

        try
        {
            if (!await _handledMessages.WasHandledAsync(metadata.HandledKey, cancellationToken))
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
        _metrics.SkippedMessages.Add(1, new TagList { { "route66.message.type", messageType.FullName }, { "route66.skip_reason", AlreadyHandled } });
        Activity.Current?.SetTag("route66.skip_reason", AlreadyHandled);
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
            await _handledMessages.RememberAsync(metadata.HandledKey, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            CoreLog.HandledMessageNotRemembered(_logger, exception, messageType.FullName, metadata.MessageId);
        }
    }

    // "application/json; charset=utf-8" is still application/json. A message without a content type is assumed to match.
    private static bool IsSameMediaType(string contentType, string expectedContentType)
    {
        if (string.IsNullOrEmpty(contentType))
        {
            return true;
        }

        var mediaType = contentType.Split(';')[0].Trim();
        var expectedMediaType = expectedContentType.Split(';')[0].Trim();

        return string.Equals(mediaType, expectedMediaType, StringComparison.OrdinalIgnoreCase);
    }
}
