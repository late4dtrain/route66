using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Messaging;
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
    private readonly SagaSweep _maintenance;

    internal SagaRecoveryOperations(ISagaStateStore store, SagaSettings settings, SagaUnsentMessageResender resender,
        IEnumerable<SagaDeadlineHandler> handlers, ILogger logger)
    {
        _store = store;
        _settings = settings;
        _maintenance = new SagaSweep(settings);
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

    internal static void ValidateText(string value, string name)
    {
        if (value is not { Length: <= 128 } || !MessageMetadata.IsValidIdentifier(value))
            throw new ArgumentException("Supply 1 to 128 printable characters.", name);
    }

    /// <summary>Run one bounded pass without waiting for the automatic resend interval.</summary>
    public async Task<int> DrainAsync(CancellationToken token = default)
    {
        var sent = await _resender.DrainAsync(token);
        return sent + await MaintainAsync(token);
    }

    internal Task<int> MaintainAsync(CancellationToken token)
    {
        if (_store is not ISagaMaintenanceQuery) return Task.FromResult(0);

        var reader = new SagaReader(_store, _settings);
        var now = _settings.Clock.GetUtcNow();
        return _maintenance.RunAsync(reader, SagaPageKind.Maintenance, now, async (name, item) =>
        {
            try
            {
                return await MaintainOneAsync(name, item, now, reader, token);
            }
            catch (SagaConflictException)
            {
                // Aborting an in-flight renewal also invalidates the lease. Preserve the caller's cancellation.
                token.ThrowIfCancellationRequested();
                Worker.LeaseLost();
                _settings.Metrics.Recovery("lease_lost");
            }
            catch (Exception error) when (!token.IsCancellationRequested && reader.HasTime)
            {
                SagaLog.MaintenanceFailed(_logger, error, name, item.Key);
            }
            return false;
        }, token);
    }

    private async Task<bool> MaintainOneAsync(string name, SagaCandidate item, DateTimeOffset now,
        SagaReader reader, CancellationToken token)
    {
        if (await reader.FindAsync(name, item, token) is not { } stored || stored.UnsentMessages is not null ||
            stored.MaintenanceAt is not { } due || due > now) return false;
        var history = SagaHistory.Read(stored);
        if (!history.BelongsTo(_settings, name)) return false;
        var key = item.Key;
        var expired = history.Markers?.Count(marker => marker.ExpiresAt <= now) ?? 0;
        history.Prune(now);
        var deadline = history.Deadlines?.Where(item => item.InstanceId == history.InstanceId &&
                item.QuarantineRevision is null && item.EligibleAt <= now)
            .OrderBy(item => item.EligibleAt).FirstOrDefault();
        if (deadline is not null)
        {
            Worker.Attempt();
            await ExecuteDeadlineAsync(name, key, stored, history, deadline, token);
            if (expired > 0) Worker.Progress(_settings.Clock.GetUtcNow(), expired);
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
