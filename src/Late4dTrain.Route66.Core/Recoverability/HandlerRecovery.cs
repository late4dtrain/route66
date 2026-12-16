using System.Diagnostics;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Logging;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.Recoverability;

// A receiver unwraps this signal before reporting the original failure to a query caller.
internal sealed class RejectedHandlerException : Exception
{
    public RejectedHandlerException(Exception failure) : base(failure.Message, failure) { }
}

// State shared only by attempts of this single dispatch. A separate send with the same metadata
// starts with an empty collection. Event handlers run sequentially.
internal sealed class HandlerAttempts
{
    private Dictionary<object, object>? _items;

    public TState GetOrCreate<TState>(object owner) where TState : class, new()
    {
        _items ??= new();
        if (!_items.TryGetValue(owner, out var state))
        {
            _items.Add(owner, state = new TState());
        }

        return (TState)state;
    }
}

internal sealed class HandlerRecovery
{
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;

    public HandlerRecovery(TimeProvider clock, ILogger logger, Route66Metrics metrics)
    {
        _clock = clock;
        _logger = logger;
        _metrics = metrics;
    }

    public async Task<bool> RetryAsync(RecoverabilityPolicy policy, Type contract, MessageMetadata metadata,
        Exception failure, int retries, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool retryable;
        try
        {
            retryable = policy.ShouldRetry?.Invoke(failure) ?? true;
        }
        catch (Exception classifierError)
        {
            // A broken classifier must not replace the handler failure or trigger endless redelivery.
            CoreLog.RetryClassificationFailed(_logger, classifierError, metadata.MessageId);
            retryable = false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!retryable || retries >= policy.MaxRetries)
        {
            var reject = metadata.IsBrokerDelivery && (!retryable || policy.OnExhaustion == RetryExhaustionAction.DeadLetter);
            CoreLog.HandlerRetriesStopped(_logger, failure, contract.FullName, metadata.MessageId, retries,
                reject ? "DeadLetter" : "TransportDefault");
            if (reject)
            {
                throw new RejectedHandlerException(failure);
            }

            return false;
        }

        var retryNumber = retries + 1;
        var delay = policy.DelayFor(retryNumber);
        CoreLog.HandlerRetryScheduled(_logger, failure, contract.FullName, metadata.MessageId, delay, retryNumber, policy.MaxRetries);
        if (delay > TimeSpan.Zero)
        {
            await _clock.Delay(delay, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        _metrics.HandlerRetries.Add(1, new TagList
        {
            { MessagingTags.Route66MessageType, contract.FullName },
            { MessagingTags.ErrorType, failure.GetType().FullName }
        });
        return true;
    }
}
