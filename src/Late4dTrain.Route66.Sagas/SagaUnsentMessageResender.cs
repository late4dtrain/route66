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
    private readonly SagaSweep _resends;
    private readonly SagaSweep _drains;
    private DateTimeOffset? _continuationCutoff;

    public SagaUnsentMessageResender(ISagaStateStore store, IRoute66Router router, TimeProvider timeProvider, ILogger logger,
        TimeSpan resendAfter, SagaSettings settings)
    {
        _store = store;
        _router = router;
        _timeProvider = timeProvider;
        _logger = logger;
        _settings = settings;
        _resends = new SagaSweep(settings);
        _drains = new SagaSweep(settings);
        ResendAfter = resendAfter;
    }

    // How long a saga's messages may stay unsent before the resender sends them. Shorter than that, they are most likely
    // still being sent by the step that stored them.
    public TimeSpan ResendAfter { get; }

    internal Task<int> DrainAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_settings.SagaNames.Count == 0) return Task.FromResult(0);
        return _store is ISagaPageQuery ? SweepAsync(_drains, DateTimeOffset.MaxValue, token)
            : SendPageAsync(DateTimeOffset.MaxValue, token);
    }

    // Returns how many sagas it found with messages to send.
    public async Task<int> ResendAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_settings.SagaNames.Count == 0)
        {
            return 0;
        }

        var currentCutoff = _timeProvider.GetUtcNow() - ResendAfter;
        if (_store is ISagaPageQuery) return await SweepAsync(_resends, currentCutoff, cancellationToken);
        var cutoff = _continuationCutoff ?? currentCutoff;
        _continuationCutoff = null;
        return await SendPageAsync(cutoff, cancellationToken, currentCutoff);
    }

    private Task<int> SweepAsync(SagaSweep sweep, DateTimeOffset cutoff, CancellationToken token)
    {
        var reader = new SagaReader(_store, _settings);
        return sweep.RunAsync(reader, SagaPageKind.Pending, cutoff, async (name, item) =>
        {
            var result = await SendOneAsync(reader, new SagaIdentity(name, item.Key), item, false, token);
            return result.Attempted;
        }, token);
    }

    // A custom store without keyset support gets one fixed prefix. Preserve the
    // existing deferral behaviour, but never double the requested count.
    private async Task<int> SendPageAsync(DateTimeOffset cutoff, CancellationToken cancellationToken,
        DateTimeOffset? currentCutoff = null)
    {
        var reader = new SagaReader(_store, _settings);
        var limit = _settings.ReadLimits.MaxRecords;
        Task<IReadOnlyList<SagaIdentity>> FindAsync(DateTimeOffset before) =>
            reader.ReadAsync(ct => _store is ISagaOutboxQuery scoped
                ? scoped.FindWithUnsentMessagesAsync(_settings.SagaNames, before, limit, ct)
                : _store.FindWithUnsentMessagesAsync(before, limit, ct), cancellationToken);
        var sagas = await FindAsync(cutoff);
        if (sagas.Count == 0 && currentCutoff is { } now && cutoff < now)
        {
            // An empty trailing page has consumed no record budget. Wrap once using the same clock.
            cutoff = now;
            sagas = await FindAsync(cutoff);
        }
        var madeProgress = false;
        var count = 0;
        var seen = new HashSet<(string, string)>();
        foreach (var saga in sagas.Take(limit))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!reader.HasTime || count == SagasPerRound) break;
            if (!_settings.SagaNames.Contains(saga.SagaName) || !seen.Add((saga.SagaName, saga.SagaKey))) continue;
            var result = await SendOneAsync(reader, saga, new SagaCandidate(saga.SagaKey, string.Empty),
                sagas.Count >= SagasPerRound, cancellationToken);
            if (result.Attempted) count++;
            madeProgress |= result.Progress;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (cutoff != DateTimeOffset.MaxValue)
            _continuationCutoff = count == SagasPerRound && madeProgress ? cutoff : null;
        return count;
    }

    private async Task<(bool Attempted, bool Progress)> SendOneAsync(SagaReader reader, SagaIdentity saga,
        SagaCandidate item, bool deferOnFailure, CancellationToken token)
    {
        StoredSagaState? owned = null;
        try
        {
            var stored = await reader.FindAsync(saga.SagaName, item, token);
            if (stored?.UnsentMessages is null) return default;
            var history = SagaHistory.Read(stored);
            if (!history.BelongsTo(_settings, saga.SagaName)) return default;
            // Never refresh an unreadable batch or a record owned by another application.
            var batch = UnsentMessages.Read(stored.UnsentMessages);
            owned = stored;
            await UnsentMessages.SendAndClearAsync(_store, _router, saga.SagaName, saga.SagaKey, stored,
                token, settings: _settings, snapshot: (history, batch));
            SagaLog.UnsentMessagesResent(_logger, saga.SagaName, saga.SagaKey);
            return (true, true);
        }
        catch (SagaSendBlockedException) when (!token.IsCancellationRequested)
        {
            return default;
        }
        catch (Exception error) when (!token.IsCancellationRequested && (owned is not null || reader.HasTime))
        {
            SagaLog.ResendingFailed(_logger, error, saga.SagaName, saga.SagaKey);
            if (owned is null && SagaHistory.IsUnreadable(error)) return default;
            return (true, deferOnFailure && owned is not null && await DeferAsync(saga, owned, token));
        }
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
