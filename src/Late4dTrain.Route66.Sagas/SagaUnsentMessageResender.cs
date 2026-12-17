using System;
using System.Collections.Generic;
using System.Linq;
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
    private readonly SagaSettings _settings;
    private DateTimeOffset? _continuationCutoff;

    public SagaUnsentMessageResender(ISagaStateStore store, IRoute66Router router, TimeProvider timeProvider, ILogger logger,
        TimeSpan resendAfter, SagaSettings settings)
    {
        _store = store;
        _router = router;
        _timeProvider = timeProvider;
        _logger = logger;
        _settings = settings;
        ResendAfter = resendAfter;
    }

    // How long a saga's messages may stay unsent before the resender sends them. Shorter than that, they are most likely
    // still being sent by the step that stored them.
    public TimeSpan ResendAfter { get; }

    internal Task<int> DrainAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return _settings.SagaNames.Count == 0 ? Task.FromResult(0) : SendPageAsync(DateTimeOffset.MaxValue, token);
    }

    // Returns how many sagas it found with messages to send.
    public async Task<int> ResendAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_settings.SagaNames.Count == 0)
        {
            return 0;
        }

        // Keep the same cutoff across full pages. Even a store scanning in key order (Azure Tables) then
        // excludes failures refreshed on earlier pages, however many intervals the backlog takes to drain.
        var currentCutoff = _timeProvider.GetUtcNow() - ResendAfter;
        var cutoff = _continuationCutoff ?? currentCutoff;
        _continuationCutoff = null;
        var count = await SendPageAsync(cutoff, cancellationToken);
        if (count == 0 && cutoff < currentCutoff)
        {
            // The previous page was exactly full. Start the next pass without losing a sweep.
            return await SendPageAsync(currentCutoff, cancellationToken);
        }

        return count;
    }

    private async Task<int> SendPageAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var madeProgress = false;
        var count = 0;
        var limit = SagasPerRound;
        var seen = new HashSet<(string, string)>();
        while (true)
        {
            var sagas = _store is ISagaOutboxQuery scoped
                ? await scoped.FindWithUnsentMessagesAsync(_settings.SagaNames, cutoff, limit, cancellationToken)
                : await _store.FindWithUnsentMessagesAsync(cutoff, limit, cancellationToken);
            foreach (var saga in sagas)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_settings.SagaNames.Contains(saga.SagaName) || !seen.Add((saga.SagaName, saga.SagaKey)))
                {
                    continue;
                }

                StoredSagaState? owned = null;
                try
                {
                    var stored = await _store.FindAsync(saga.SagaName, saga.SagaKey, cancellationToken);
                    if (stored?.UnsentMessages is not null)
                    {
                        var history = SagaHistory.Read(stored);
                        if (!history.BelongsTo(_settings, saga.SagaName))
                        {
                            continue;
                        }

                        // A newer worker may understand this format. Do not count or refresh unreadable batches.
                        var batch = UnsentMessages.Read(stored.UnsentMessages);
                        owned = stored;
                        await UnsentMessages.SendAndClearAsync(_store, _router, saga.SagaName, saga.SagaKey, stored,
                            cancellationToken, settings: _settings, snapshot: (history, batch));
                        SagaLog.UnsentMessagesResent(_logger, saga.SagaName, saga.SagaKey);
                    }

                    madeProgress = true;
                }
                catch (SagaSendBlockedException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Blocked records must not use the quota or starve the next eligible page.
                    continue;
                }
                catch (Exception exception) when (owned is null && !cancellationToken.IsCancellationRequested && SagaHistory.IsUnreadable(exception))
                {
                    // Never update a record with unknown ownership or let it block later records.
                    SagaLog.ResendingFailed(_logger, exception, saga.SagaName, saga.SagaKey);
                    continue;
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    SagaLog.ResendingFailed(_logger, exception, saga.SagaName, saga.SagaKey);
                    if (sagas.Count >= SagasPerRound && owned is not null)
                    {
                        madeProgress |= await DeferAsync(saga, owned, cancellationToken);
                    }
                }

                if (++count == SagasPerRound)
                {
                    break;
                }
            }

            if (count == SagasPerRound || sagas.Count < limit || limit == int.MaxValue)
            {
                break;
            }

            // A custom store can omit the name filter. A shared name can also contain another source's
            // messages. Widen the search without sending twice or refreshing somebody else's records.
            limit = limit > int.MaxValue / 2 ? int.MaxValue : limit * 2;
        }

        cancellationToken.ThrowIfCancellationRequested();
        // A store outage that prevented the entire page from advancing should not pin the cutoff.
        if (cutoff != DateTimeOffset.MaxValue)
        {
            _continuationCutoff = count == SagasPerRound && madeProgress ? cutoff : null;
        }
        return count;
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
