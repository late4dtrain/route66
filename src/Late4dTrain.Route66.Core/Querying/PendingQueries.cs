using System.Collections.Concurrent;
using System.Diagnostics;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Logging;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.Querying;

// The queries this application has sent over a broker and is still waiting on, by message id. A broker transport has
// one per address its answers come back to: everything that arrives there goes to TryAnswer, which finds the query by
// the answer's causation id.
public partial class PendingQueries
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<MessageEnvelope>> _waiting = new();
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;

    public PendingQueries(ILogger? logger = null, Route66Metrics? metrics = null)
        : this(logger, metrics, null, null) { }

    public PendingQueries(ILogger? logger, Route66Metrics? metrics, BrokerQueryOptions? limits, TimeProvider? clock)
    {
        _logger = logger ?? NullLogger.Instance;
        _metrics = metrics ?? Route66Metrics.Shared;
        _limits = limits?.Snapshot() ?? new BrokerQueryOptions();
        _clock = clock ?? TimeProvider.System;
    }

    // How many queries are waiting for their answer.
    public int Count => _waiting.Count;

    // Call it before sending the query, so that an answer that comes back at once isn't missed, and dispose the result
    // once done with it. destinationName is where the query was sent, and messagingSystem the broker's OpenTelemetry name.
    public ExpectedAnswer Expect(MessageEnvelope query, Type queryType, string messagingSystem, string destinationName)
    {
        var answer = new TaskCompletionSource<MessageEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_waiting.TryAdd(query.Id, answer))
        {
            throw new InvalidOperationException($"A query with message id {query.Id} is already waiting for its answer.");
        }

        return new ExpectedAnswer(this, query, queryType, messagingSystem, destinationName, answer);
    }

    // Hands an answer to the query waiting for it. Returns false when none is: the query has stopped waiting, because it
    // timed out or was cancelled, or this is a second answer to it.
    public bool TryAnswer(MessageEnvelope answer)
    {
        if (answer.CausationId is not null && _waiting.TryRemove(answer.CausationId, out var waiting))
        {
            return waiting.TrySetResult(answer);
        }

        CoreLog.AnswerNotExpected(_logger, answer.Type, answer.Id, answer.CausationId);
        return false;
    }

    private void StopWaiting(string queryMessageId, TaskCompletionSource<MessageEnvelope> answer)
    {
        // TryAnswer may already have released the ID for a new query. On .NET Standard this
        // overload of Remove checks the key and value together under the dictionary's lock.
        ICollection<KeyValuePair<string, TaskCompletionSource<MessageEnvelope>>> waiters = _waiting;
        waiters.Remove(new(queryMessageId, answer));
    }

    // One query's wait for its answer.
    public sealed class ExpectedAnswer : IDisposable
    {
        private readonly PendingQueries _pending;
        private readonly MessageEnvelope _query;
        private readonly Type _queryType;
        private readonly string _messagingSystem;
        private readonly string _destinationName;
        private readonly TaskCompletionSource<MessageEnvelope> _answer;
        private readonly long _startedAt = Stopwatch.GetTimestamp();

        internal ExpectedAnswer(
            PendingQueries pending,
            MessageEnvelope query,
            Type queryType,
            string messagingSystem,
            string destinationName,
            TaskCompletionSource<MessageEnvelope> answer)
        {
            _pending = pending;
            _query = query;
            _queryType = queryType;
            _messagingSystem = messagingSystem;
            _destinationName = destinationName;
            _answer = answer;
        }

        // Waits up to timeout for the answer and reads its result with serializer: null when the answer has no data.
        // Throws QueryFailedException when the answering application sent a failure, and QueryTimeoutException when no
        // answer came in time. Either way, the query has stopped waiting once it returns.
        public async Task<TResult> ReadAsync<TResult>(TimeSpan timeout, IMessageSerializer serializer, CancellationToken cancellationToken = default)
        {
            string? errorType = null;
            try
            {
                var result = await ReadCoreAsync<TResult>(timeout, serializer, cancellationToken);
                LogSuccess();
                return result;
            }
            catch (Exception exception)
            {
                errorType = exception.GetType().FullName;
                throw;
            }
            finally
            {
                _pending.StopWaiting(_query.Id, _answer);
                RecordDuration(errorType);
            }
        }

        internal async Task<TResult> ReadCoreAsync<TResult>(TimeSpan timeout, IMessageSerializer serializer,
            CancellationToken cancellationToken, TimeSpan? totalBudget = null)
        {
            var answer = await WaitAsync(timeout, cancellationToken, totalBudget);
            return await ReadResultAsync<TResult>(answer, serializer, cancellationToken);
        }

        internal void LogSuccess() =>
            CoreLog.QueryAnswered(_pending._logger, _queryType.FullName, _query.Id, Durations.SecondsSince(_startedAt) * 1000);

        public void Dispose()
        {
            _pending.StopWaiting(_query.Id, _answer);
        }

        private async Task<MessageEnvelope> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken, TimeSpan? totalBudget)
        {
            using var stopWaiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var timedOut = _pending._clock.Delay(timeout, stopWaiting.Token);
            var finished = await Task.WhenAny(_answer.Task, timedOut);
            stopWaiting.Cancel();

            if (finished == _answer.Task)
            {
                return await _answer.Task;
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw new QueryTimeoutException(_queryType, _query.Id, _destinationName, totalBudget ?? timeout);
        }

        private async Task<TResult> ReadResultAsync<TResult>(MessageEnvelope answer, IMessageSerializer serializer, CancellationToken cancellationToken)
        {
            if (answer.Type == QueryAnswers.AnsweredType(_query.Type))
            {
                return answer.Data.IsEmpty
                    ? default!
                    : (TResult)await serializer.DeserializeAsync(answer.Data, typeof(TResult), cancellationToken);
            }

            if (answer.Type == QueryAnswers.FailedType(_query.Type))
            {
                var failure = (QueryFailure)await serializer.DeserializeAsync(answer.Data, typeof(QueryFailure), cancellationToken);
                throw new QueryFailedException(_queryType, _query.Id, answer.Source, failure.ErrorType, failure.Message);
            }

            throw new QueryFailedException(_queryType, _query.Id, answer.Source, QueryAnswers.RejectedErrorType,
                $"The answer is a {answer.Type}, not {QueryAnswers.AnsweredType(_query.Type)} or {QueryAnswers.FailedType(_query.Type)}.");
        }

        internal void RecordDuration(string? errorType)
        {
            var tags = new TagList
            {
                { MessagingTags.Route66MessageType, _queryType.FullName },
                { MessagingTags.System, _messagingSystem },
                { MessagingTags.DestinationName, _destinationName }
            };
            if (errorType is not null)
            {
                tags.Add(MessagingTags.ErrorType, errorType);
            }

            _pending._metrics.QueryDuration.TryRecord(Durations.SecondsSince(_startedAt), tags);
        }
    }
}
