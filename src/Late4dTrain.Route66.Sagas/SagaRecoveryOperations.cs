using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.Sagas;

/// <summary>Metadata for the current head only. State and message bodies stay in the store.</summary>
public sealed class SagaPendingSend
{
    internal SagaPendingSend(string key, string version, SagaHistory history, UnsentMessage message)
    {
        SagaKey = key;
        Revision = version;
        InstanceId = history.InstanceId;
        MessageId = message.MessageId;
        Contract = message.Type;
        Attempts = history.Failure?.Attempts ?? 0;
        RetryAt = history.Failure?.RetryAt;
        FirstFailure = history.Failure?.FirstFailure;
        ReasonCode = history.Failure?.Code;
        Quarantined = history.Failure?.Quarantined == true;
    }

    public string SagaKey { get; }
    public string Revision { get; }
    public string InstanceId { get; }
    public string MessageId { get; }
    public string Contract { get; }
    public int Attempts { get; }
    public DateTimeOffset? RetryAt { get; }
    public DateTimeOffset? FirstFailure { get; }
    public string? ReasonCode { get; }
    public bool Quarantined { get; }
}

public sealed class SagaResumeResult
{
    internal SagaResumeResult(SagaResumeAudit entry)
    {
        OperationId = entry.OperationId;
        Reason = entry.Reason;
        At = entry.At;
        MessageId = entry.Failure.MessageId;
        PreviousAttempts = entry.Failure.Attempts;
        ReasonCode = entry.Failure.Code;
        Revision = entry.Revision;
        InstanceId = entry.InstanceId;
    }

    public string OperationId { get; }
    public string Reason { get; }
    public string Revision { get; }
    public string InstanceId { get; }
    public DateTimeOffset At { get; }
    public string MessageId { get; }
    public int PreviousAttempts { get; }
    public string ReasonCode { get; }
}

public sealed class SagaRecoveryPage
{
    internal SagaRecoveryPage(IReadOnlyList<SagaPendingSend> items, string? afterKey)
    {
        Items = items;
        AfterKey = afterKey;
    }

    public IReadOnlyList<SagaPendingSend> Items { get; }
    public string? AfterKey { get; }
}

/// <summary>Owner-scoped saga recovery and maintenance. Enforce operator authorisation before calling these methods.</summary>
public sealed partial class SagaRecoveryOperations
{
    private readonly ISagaStateStore _store;
    private readonly SagaSettings _settings;
    private readonly SagaUnsentMessageResender _resender;
    private readonly IReadOnlyList<SagaDeadlineHandler> _handlers;
    private readonly ILogger _logger;
    private readonly Dictionary<string, string?> _cursors = new(StringComparer.Ordinal);

    internal SagaRecoveryOperations(ISagaStateStore store, SagaSettings settings, SagaUnsentMessageResender resender,
        IEnumerable<SagaDeadlineHandler> handlers, ILogger logger)
    {
        _store = store;
        _settings = settings;
        _resender = resender;
        _handlers = handlers.ToList();
        _logger = logger;
    }

    private async Task<(StoredSagaState Stored, SagaHistory History)?> OwnedAsync(
        string name, string key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_settings.SagaNames.Contains(name) || await _store.FindAsync(name, key, token) is not { } stored)
        {
            return null;
        }
        var history = SagaHistory.Read(stored);
        return history.BelongsTo(_settings, name) ? (stored, history) : null;
    }

    public async Task<SagaPendingSend?> PreviewAsync(string sagaName, string sagaKey, CancellationToken token = default)
    {
        var owned = await OwnedAsync(sagaName, sagaKey, token);
        return owned?.Stored.UnsentMessages is { } pending
            ? new SagaPendingSend(sagaKey, owned.Value.Stored.Version, owned.Value.History, UnsentMessages.Read(pending)[0])
            : null;
    }

    public async Task<SagaRecoveryPage> ListAsync(string sagaName, string? afterKey = null,
        int pageSize = 50, CancellationToken token = default)
    {
        if (pageSize < 1 || pageSize > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        }
        if (_store is not ISagaMaintenanceQuery query || !_settings.SagaNames.Contains(sagaName))
        {
            throw new InvalidOperationException("Listing requires a registered saga and a store with ISagaMaintenanceQuery.");
        }
        var items = new List<SagaPendingSend>();
        while (items.Count < pageSize)
        {
            var count = pageSize - items.Count;
            var keys = await query.FindMaintenanceKeysAsync(sagaName, null, afterKey, count, token);
            foreach (var key in keys)
            {
                try
                {
                    if (await PreviewAsync(sagaName, key, token) is { } item)
                    {
                        items.Add(item);
                    }
                }
                catch (Exception error) when (!token.IsCancellationRequested && SagaHistory.IsUnreadable(error))
                {
                    // One malformed record must not hide the other recoverable heads on its page.
                    SagaLog.MaintenanceFailed(_logger, error, sagaName, key);
                }
            }
            if (keys.Count < count)
            {
                return new SagaRecoveryPage(items, null);
            }
            if (afterKey == keys[keys.Count - 1])
            {
                throw new InvalidOperationException("The saga store did not advance the page cursor.");
            }
            afterKey = keys[keys.Count - 1];
        }

        // Only a key already visible to this owner can leave the store as a cursor.
        return new SagaRecoveryPage(items, items[items.Count - 1].SagaKey);
    }

    public async Task<IReadOnlyList<SagaResumeResult>> AuditAsync(string sagaName, string sagaKey, CancellationToken token = default)
    {
        var owned = await OwnedAsync(sagaName, sagaKey, token);
        return owned?.History.Resumes?.Select(entry => new SagaResumeResult(entry)).ToArray() ?? Array.Empty<SagaResumeResult>();
    }

    public async Task<SagaResumeResult> ResumeAsync(string sagaName, string sagaKey, string revision,
        string operationId, string reason, CancellationToken token = default)
    {
        ValidateText(operationId, nameof(operationId));
        ValidateText(reason, nameof(reason));
        if (_settings.SendRetryPolicy is null)
        {
            throw new InvalidOperationException("Configure a bounded retry policy before resuming a send.");
        }
        for (var attempt = 0; ; attempt++)
        {
            var (stored, history) = await OwnedAsync(sagaName, sagaKey, token)
                ?? throw new InvalidOperationException("The saga is missing or belongs to a different owner.");
            var prior = history.Resumes?.SingleOrDefault(entry => entry.OperationId == operationId);
            if (prior is not null)
            {
                if (prior.Revision != revision || prior.Reason != reason)
                {
                    throw new InvalidOperationException("That operation ID was already used for a different request.");
                }
                return new SagaResumeResult(prior);
            }
            if (stored.Version != revision)
            {
                throw new SagaConflictException(sagaName, sagaKey);
            }
            if (history.Failure is not { Quarantined: true } failure || stored.UnsentMessages is null ||
                UnsentMessages.Read(stored.UnsentMessages)[0].MessageId != failure.MessageId)
            {
                throw new InvalidOperationException("Only the quarantined head can be resumed.");
            }
            var entry = new SagaResumeAudit
            {
                OperationId = operationId,
                Revision = revision,
                InstanceId = history.InstanceId,
                At = _settings.Clock.GetUtcNow(),
                Reason = reason,
                Failure = failure
            };
            (history.Resumes ??= new()).Add(entry);
            history.Failure = null;
            try
            {
                await _store.UpdateAsync(sagaName, sagaKey, history.Record(stored.State, stored.UnsentMessages), revision, token);
                _settings.Metrics.Recovery("resumed");
                return new SagaResumeResult(entry);
            }
            catch (SagaConflictException) when (attempt == 0)
            {
                // A concurrent copy of the same request can have won. Verify its persisted result.
            }
        }
    }

    private static void ValidateText(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Any(char.IsControl))
        {
            throw new ArgumentException("Supply 1 to 128 printable characters.", name);
        }
    }

    /// <summary>Run one bounded pass without waiting for the automatic resend interval.</summary>
    public async Task<int> DrainAsync(CancellationToken token = default)
    {
        var sent = await _resender.DrainAsync(token);
        return sent + await MaintainAsync(token);
    }

    internal async Task<int> MaintainAsync(CancellationToken token)
    {
        if (_store is not ISagaMaintenanceQuery query)
        {
            return 0;
        }

        var processed = 0;
        foreach (var name in _settings.SagaNames)
        {
            string? after;
            lock (_cursors)
            {
                _cursors.TryGetValue(name, out after);
            }
            var now = _settings.Clock.GetUtcNow();
            var keys = await query.FindMaintenanceKeysAsync(name, now, after, 100, token);
            foreach (var key in keys)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (await MaintainOneAsync(name, key, now, token))
                    {
                        processed++;
                    }
                }
                catch (SagaConflictException)
                {
                    Worker.LeaseLost();
                    _settings.Metrics.Recovery("lease_lost");
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    SagaLog.MaintenanceFailed(_logger, error, name, key);
                }
            }
            lock (_cursors)
            {
                _cursors[name] = keys.Count == 100 ? keys[keys.Count - 1] : null;
            }
        }
        return processed;
    }

    private async Task<bool> MaintainOneAsync(string name, string key, DateTimeOffset now, CancellationToken token)
    {
        if (await OwnedAsync(name, key, token) is not { } owned || owned.Stored.UnsentMessages is not null ||
            owned.Stored.MaintenanceAt is not { } due || due > now)
        {
            return false;
        }
        var (stored, history) = owned;
        var expired = history.Markers?.Count(marker => marker.ExpiresAt <= now) ?? 0;
        history.Prune(now);
        var deadline = history.Deadlines?.Where(item => item.InstanceId == history.InstanceId &&
                (item.LeaseUntil ?? item.DueAt) <= now)
            .OrderBy(item => item.DueAt).FirstOrDefault();
        if (deadline is not null)
        {
            Worker.Attempt();
            var (handler, convert) = _settings.Contracts.Resolve(name, deadline, _handlers);
            // Claim atomically with the instance. The continuation checks this lease on every optimistic retry.
            deadline.LeaseId = Guid.NewGuid().ToString("N");
            deadline.LeaseUntil = _settings.Clock.GetUtcNow().AddMinutes(2);
            await _store.UpdateAsync(name, key, history.Record(stored.State, null), stored.Version, token);
            if (expired > 0) Worker.Progress(_settings.Clock.GetUtcNow(), expired);
            await handler.Invoke(deadline, key, convert, token);
            return true;
        }

        var record = history.Record(stored.State, null);
        if (record.State is null && record.MaintenanceAt is null)
        {
            await _store.DeleteAsync(name, key, stored.Version, token);
        }
        else
        {
            await _store.UpdateAsync(name, key, record, stored.Version, token);
        }
        Worker.Progress(_settings.Clock.GetUtcNow(), expired);
        return true;
    }
}
