using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Sagas;

/// <summary>One timer on a specific instance. No workflow state or message body is exposed.</summary>
public sealed class SagaDeadlineSummary
{
    internal SagaDeadlineSummary(string sagaKey, SagaDeadline deadline)
    {
        SagaKey = sagaKey;
        InstanceId = deadline.InstanceId;
        Name = deadline.Name;
        Generation = deadline.Generation;
        MessageId = deadline.MessageId;
        Revision = deadline.QuarantineRevision;
        DueAt = deadline.DueAt;
        LeaseUntil = deadline.LeaseUntil;
        Attempts = deadline.Attempts;
        FirstFailure = deadline.FirstFailure;
        RetryAt = deadline.RetryAt;
        ReasonCode = deadline.ReasonCode;
    }

    public string SagaKey { get; }
    public string InstanceId { get; }
    public string Name { get; }
    public string Generation { get; }
    public string MessageId { get; }
    public string? Revision { get; }
    public bool Quarantined => Revision is not null;
    public DateTimeOffset DueAt { get; }
    public DateTimeOffset? LeaseUntil { get; }
    public int Attempts { get; }
    public DateTimeOffset? FirstFailure { get; }
    public DateTimeOffset? RetryAt { get; }
    public string? ReasonCode { get; }
}

/// <summary>Persisted operator decision. The continuation still runs through the normal deadline worker.</summary>
public sealed class SagaDeadlineResume
{
    [JsonInclude] public string OperationId { get; private set; } = null!;
    [JsonInclude] public string OperatorId { get; private set; } = null!;
    [JsonInclude] public string Reason { get; private set; } = null!;
    [JsonInclude] public string InstanceId { get; private set; } = null!;
    [JsonInclude] public string Name { get; private set; } = null!;
    [JsonInclude] public string Generation { get; private set; } = null!;
    [JsonInclude] public string MessageId { get; private set; } = null!;
    [JsonInclude] public string Revision { get; private set; } = null!;
    [JsonInclude] public int PreviousAttempts { get; private set; }
    [JsonInclude] public string ReasonCode { get; private set; } = null!;
    [JsonInclude, JsonRequired] public DateTimeOffset At { get; private set; }

    internal static SagaDeadlineResume Record(SagaDeadline timer, DateTimeOffset at, string operationId,
        string operatorId, string reason) => new()
        {
            OperationId = operationId,
            OperatorId = operatorId,
            Reason = reason,
            InstanceId = timer.InstanceId,
            Name = timer.Name,
            Generation = timer.Generation,
            Revision = timer.QuarantineRevision!,
            MessageId = timer.MessageId,
            PreviousAttempts = timer.Attempts,
            ReasonCode = timer.ReasonCode!,
            At = at
        };

    internal bool Valid() =>
        Guid.TryParseExact(Revision, "N", out _) && PreviousAttempts > 0 &&
        MessageMetadata.IsValidIdentifier(InstanceId) && MessageMetadata.IsValidIdentifier(Name) &&
        MessageMetadata.IsValidIdentifier(Generation) && MessageMetadata.IsValidIdentifier(MessageId) &&
        MessageMetadata.IsValidIdentifier(OperationId) && MessageMetadata.IsValidIdentifier(OperatorId) &&
        MessageMetadata.IsValidIdentifier(Reason) && MessageMetadata.IsValidIdentifier(ReasonCode);
}

public sealed partial class SagaRecoveryOperations
{
    /// <summary>Read one key in ordinal timer-name order. Pass the last visible name to continue.</summary>
    public async Task<IReadOnlyList<SagaDeadlineSummary>> ListDeadlinesAsync(string sagaName, string sagaKey,
        string? afterName = null, int pageSize = 50, CancellationToken token = default)
    {
        if (pageSize is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(pageSize));
        var reader = new SagaReader(_store, _settings);
        if (await reader.ReadAsync(ct => OwnedAsync(sagaName, sagaKey, ct), token) is not { } owned ||
            owned.History.Deadlines is not { } timers)
            return Array.Empty<SagaDeadlineSummary>();
        return timers.Where(d => string.CompareOrdinal(d.Name, afterName) > 0)
            .OrderBy(d => d.Name, StringComparer.Ordinal).Take(Math.Min(pageSize, _settings.ReadLimits.MaxRecords))
            .Select(d => new SagaDeadlineSummary(sagaKey, d)).ToArray();
    }

    /// <summary>Return the most recent operator decisions for this key, newest first.</summary>
    public async Task<IReadOnlyList<SagaDeadlineResume>> DeadlineAuditAsync(string sagaName, string sagaKey,
        int limit = 50, CancellationToken token = default)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        var owned = await OwnedAsync(sagaName, sagaKey, token);
        return owned?.History.DeadlineResumes?.AsEnumerable().Reverse().Take(limit).ToArray() ?? Array.Empty<SagaDeadlineResume>();
    }

    /// <summary>Resume only a reviewed timer generation. Authenticate and authorise the actor before calling.</summary>
    public async Task<SagaDeadlineResume> ResumeDeadlineAsync(string sagaName, string sagaKey, string instanceId,
        string name, string generation, string revision, string operationId, string operatorId, string reason,
        CancellationToken token = default)
    {
        ValidateText(operationId, nameof(operationId));
        ValidateText(operatorId, nameof(operatorId));
        ValidateText(reason, nameof(reason));
        ValidateText(name, nameof(name));
        if (!Guid.TryParseExact(revision, "N", out _)) throw new SagaConflictException(sagaName, sagaKey);

        for (var attempt = 0; ; attempt++)
        {
            var (stored, history) = await OwnedAsync(sagaName, sagaKey, token)
                ?? throw new InvalidOperationException("The saga is missing or belongs to a different owner.");
            var prior = history.DeadlineResumes?.SingleOrDefault(d => d.OperationId == operationId);
            if (prior is not null)
            {
                if (prior.InstanceId != instanceId || prior.Name != name || prior.Generation != generation ||
                    prior.Revision != revision || prior.OperatorId != operatorId || prior.Reason != reason)
                    throw new InvalidOperationException("That operation ID was already used for a different request.");
                return prior;
            }

            var timer = history.Deadlines?.SingleOrDefault(d => d.Name == name);
            if (timer is null || stored.State is null || timer.InstanceId != instanceId ||
                timer.Generation != generation || timer.QuarantineRevision != revision)
                throw new SagaConflictException(sagaName, sagaKey);

            var now = _settings.Clock.GetUtcNow();
            var entry = SagaDeadlineResume.Record(timer, now, operationId, operatorId, reason);
            (history.DeadlineResumes ??= new()).Add(entry);
            timer.QuarantineRevision = null;
            timer.ReasonCode = null;
            timer.FirstFailure = null;
            timer.Attempts = 0;
            try
            {
                await _store.UpdateAsync(sagaName, sagaKey, history.Record(stored.State, stored.UnsentMessages), stored.Version, token);
                _settings.Metrics.Recovery("deadline_resumed");
                return entry;
            }
            catch (SagaConflictException) when (attempt == 0)
            {
                // A concurrent copy can have succeeded. Verify ownership and the exact decision again.
            }
        }
    }
}
