using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Routers;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.Sagas;

// Sends messages that sagas stored but couldn't send: because sending failed after the step was saved, or because the
// application stopped in between. A hosted service runs it on an interval.
internal class SagaUnsentMessageResender
{
    private const int SagasPerRound = 100;

    private readonly ISagaStateStore _store;
    private readonly IRoute66Router _router;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private DateTimeOffset? _continuationCutoff;

    public SagaUnsentMessageResender(ISagaStateStore store, IRoute66Router router, TimeProvider timeProvider, ILogger logger, TimeSpan resendAfter)
    {
        _store = store;
        _router = router;
        _timeProvider = timeProvider;
        _logger = logger;
        ResendAfter = resendAfter;
    }

    // How long a saga's messages may stay unsent before the resender sends them. Shorter than that, they are most likely
    // still being sent by the step that stored them.
    public TimeSpan ResendAfter { get; }

    // Returns how many sagas it found with messages to send.
    public async Task<int> ResendAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Keep the same cutoff across full pages. Even a store scanning in key order (Azure Tables) then
        // excludes failures refreshed on earlier pages, however many intervals the backlog takes to drain.
        var currentCutoff = _timeProvider.GetUtcNow() - ResendAfter;
        var cutoff = _continuationCutoff ?? currentCutoff;
        _continuationCutoff = null;
        var sagas = await _store.FindWithUnsentMessagesAsync(cutoff, SagasPerRound, cancellationToken);
        if (sagas.Count == 0 && cutoff < currentCutoff)
        {
            // The previous page was exactly full. Start the next pass without losing a sweep.
            cutoff = currentCutoff;
            sagas = await _store.FindWithUnsentMessagesAsync(cutoff, SagasPerRound, cancellationToken);
        }

        var fullPage = sagas.Count == SagasPerRound;
        var madeProgress = false;
        foreach (var saga in sagas)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StoredSagaState? stored = null;
            try
            {
                stored = await _store.FindAsync(saga.SagaName, saga.SagaKey, cancellationToken);
                if (stored?.UnsentMessages is not null)
                {
                    await UnsentMessages.SendAndClearAsync(_store, _router, saga.SagaName, saga.SagaKey, stored, cancellationToken);
                    SagaLog.UnsentMessagesResent(_logger, saga.SagaName, saga.SagaKey);
                }

                madeProgress = true;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                SagaLog.ResendingFailed(_logger, exception, saga.SagaName, saga.SagaKey);
                if (fullPage && stored?.UnsentMessages is not null)
                {
                    madeProgress |= await DeferAsync(saga, stored, cancellationToken);
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        // A store outage that prevented the entire page from advancing should not pin the cutoff.
        _continuationCutoff = fullPage && madeProgress ? cutoff : null;
        return sagas.Count;
    }

    private async Task<bool> DeferAsync(SagaIdentity saga, StoredSagaState stored, CancellationToken cancellationToken)
    {
        try
        {
            // Refresh only the modification time and version. Keep the complete outbox and the original
            // version check, even if a Direct handler saved more messages before the send failed.
            await _store.UpdateAsync(saga.SagaName, saga.SagaKey, stored, stored.Version, cancellationToken);
            return true;
        }
        catch (SagaConflictException)
        {
            // A competing update or delete has already moved this record out of the page.
            return true;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            SagaLog.ResendingFailed(_logger, exception, saga.SagaName, saga.SagaKey);
            return false;
        }
    }
}
