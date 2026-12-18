using System.Text.Json;
using System.Text.Json.Serialization;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Outbox;

/// <summary>Metadata for the last failed position. No application body or exception details are included.</summary>
public sealed class OutboxFailure
{
    [JsonInclude] public string Id { get; private set; } = null!;
    [JsonInclude] public Guid Revision { get; private set; }
    [JsonInclude] public int NextIndex { get; private set; }
    [JsonInclude] public string? MessageId { get; private set; }
    [JsonInclude] public DateTimeOffset? DueAt { get; private set; }
    [JsonInclude] public string PayloadDigest { get; private set; } = null!;
    [JsonInclude] public string Reason { get; private set; } = null!;
    [JsonInclude] public int Attempts { get; private set; }
    [JsonInclude] public long TotalFailures { get; private set; }
    [JsonInclude] public DateTimeOffset FirstFailedAt { get; private set; }
    [JsonInclude] public DateTimeOffset LastFailedAt { get; private set; }
    [JsonInclude] public bool Quarantined { get; private set; }
    [JsonInclude] public IReadOnlyList<OutboxResume> Resumes { get; private set; } = Array.Empty<OutboxResume>();
    [JsonIgnore] public bool CanResume => Quarantined && Reason != "invalid_record";

    internal static OutboxFailure Read(string data, string expectedId)
    {
        OutboxFailure? failure;
        try
        {
            failure = JsonSerializer.Deserialize<OutboxFailure>(data);
        }
        catch (ArgumentException error)
        {
            // The text-to-UTF-8 conversion can reject invalid UTF-16 before parsing starts.
            throw new JsonException("Invalid outbox recovery encoding.", error);
        }
        if (failure is null || string.IsNullOrWhiteSpace(failure.Id) || expectedId != failure.Id ||
            failure.Revision == Guid.Empty || failure.NextIndex < 0 || failure.TotalFailures is < 1 or long.MaxValue ||
            failure.Attempts < 0 || failure.Attempts > failure.TotalFailures || failure.Resumes is null ||
            failure.Resumes.Any(r => r is null || r.OperationId == Guid.Empty || r.Revision == Guid.Empty ||
                string.IsNullOrWhiteSpace(r.Reason) || r.Attempts < 0 || r.NextIndex < 0) ||
            failure.Resumes.Select(r => r.OperationId).Distinct().Count() != failure.Resumes.Count ||
            failure.PayloadDigest is not { Length: 64 } || !failure.PayloadDigest.All(Uri.IsHexDigit) ||
            failure.Reason is not ("invalid_snapshot" or "route" or "send" or "checkpoint" or "budget_expired" or "snapshot_conflict" or "delivery_unknown"))
        {
            throw new JsonException("Invalid outbox recovery metadata.");
        }
        return failure;
    }

    internal static OutboxFailure Inspect(OutboxRecoveryRow row, string id)
    {
        if (row.Id == id && row.RecoveryData is { } data)
        {
            try
            {
                var failure = Read(data, id);
                if (failure.Quarantined ? row.QuarantineRevision == failure.Revision : row.QuarantineRevision is null)
                {
                    return failure;
                }
            }
            catch (JsonException)
            {
                // Retain a page position even if the provider's opaque data is unreadable.
            }
        }
        return new OutboxFailure
        {
            Id = id,
            Revision = row.QuarantineRevision ?? Guid.Empty,
            Quarantined = row.QuarantineRevision.HasValue,
            PayloadDigest = string.Empty,
            Reason = "invalid_record"
        };
    }

    private bool Expired(int cursor, DateTimeOffset now, OutboxSettings settings) =>
        NextIndex == cursor && Attempts > 0 &&
        (Attempts >= settings.MaxDeliveryAttempts || now - FirstFailedAt >= settings.MaxDeliveryAge);

    internal bool QuarantineBeforeSend(OutboxBatch batch, DateTimeOffset now, OutboxSettings settings)
    {
        // A later checkpoint can legitimately move beyond this failure. A rewind or a
        // changed snapshot could repeat a successful send or reuse an ID for different work.
        if (Quarantined || batch.NextIndex < NextIndex || batch.DueAt != DueAt ||
            DeliveryIdentity.ConsumerKey(batch.Payload) != PayloadDigest)
        {
            Reason = "snapshot_conflict";
        }
        else if (Expired(batch.NextIndex, now, settings))
        {
            // Expiry during backoff cannot resolve whether a broker accepted the last send.
            if (Reason != "delivery_unknown") Reason = "budget_expired";
        }
        else
        {
            return false;
        }

        // Preserve the original evidence and counters. No send was attempted.
        Revision = Guid.NewGuid();
        Quarantined = true;
        return true;
    }

    internal static OutboxFailure Record(OutboxBatch batch, int cursor, string? messageId, string reason,
        OutboxFailure? previous, DateTimeOffset now, OutboxSettings settings, DateTimeOffset? unresolvedSince = null)
    {
        // Each checkpoint starts a fresh retry budget for the next message, even within the same lease.
        var retry = previous?.NextIndex == cursor && previous.Attempts > 0;
        var failure = new OutboxFailure
        {
            Id = batch.Id,
            Revision = Guid.NewGuid(),
            NextIndex = cursor,
            MessageId = messageId,
            DueAt = batch.DueAt,
            PayloadDigest = previous?.PayloadDigest ?? DeliveryIdentity.ConsumerKey(batch.Payload),
            Reason = reason,
            Attempts = (retry ? previous!.Attempts : 0) + 1,
            TotalFailures = (previous?.TotalFailures ?? 0) + 1,
            FirstFailedAt = retry ? previous!.FirstFailedAt : unresolvedSince ?? now,
            LastFailedAt = now,
            Resumes = previous?.Resumes ?? Array.Empty<OutboxResume>()
        };
        failure.Quarantined = failure.Expired(cursor, now, settings);
        return failure;
    }

    internal void Resume(Guid operationId, string reason, DateTimeOffset now)
    {
        Resumes = Resumes.Append(new OutboxResume(this, operationId, reason, now)).ToArray();
        Revision = Guid.NewGuid();
        Attempts = 0;
        Quarantined = false;
    }
}

/// <summary>One accepted operator action, including the failed position and budget it replaced.</summary>
public sealed class OutboxResume
{
    [JsonInclude] public Guid OperationId { get; private set; }
    [JsonInclude] public Guid Revision { get; private set; }
    [JsonInclude] public string Reason { get; private set; } = null!;
    [JsonInclude] public DateTimeOffset ResumedAt { get; private set; }
    [JsonInclude] public int NextIndex { get; private set; }
    [JsonInclude] public int Attempts { get; private set; }
    [JsonInclude] public string FailureReason { get; private set; } = null!;
    [JsonInclude] public DateTimeOffset FirstFailedAt { get; private set; }
    [JsonInclude] public DateTimeOffset LastFailedAt { get; private set; }

    [JsonConstructor]
    internal OutboxResume() { }

    internal OutboxResume(OutboxFailure failure, Guid operationId, string reason, DateTimeOffset now)
    {
        OperationId = operationId;
        Revision = failure.Revision;
        Reason = reason;
        ResumedAt = now;
        NextIndex = failure.NextIndex;
        Attempts = failure.Attempts;
        FailureReason = failure.Reason;
        FirstFailedAt = failure.FirstFailedAt;
        LastFailedAt = failure.LastFailedAt;
    }
}

/// <summary>Inspect and resume outgoing work for the configured application only.</summary>
public sealed class OutboxRecovery
{
    private readonly OutboxDispatcher _dispatcher;
    private readonly IOutboxRecoveryStore _store;

    internal OutboxRecovery(OutboxDispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _store = (IOutboxRecoveryStore)dispatcher.Store;
    }

    /// <summary>Page quarantines by receipt ID. Pass the last returned ID to continue.</summary>
    public async Task<IReadOnlyList<OutboxFailure>> ListAsync(string? afterId = null, int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        if (pageSize is < 1 or > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        }
        if (afterId is not null)
        {
            ValidateId(afterId);
        }
        cancellationToken.ThrowIfCancellationRequested();
        await _dispatcher.EnsureReadyAsync(cancellationToken);
        var page = await _store.ListQuarantinedAsync(_dispatcher.Owner, afterId, pageSize, cancellationToken);
        return page.Select(row => OutboxFailure.Inspect(row, row.Id)).ToArray();
    }

    /// <summary>Inspect the latest failed position and resume history while the record is retained.</summary>
    public async Task<OutboxFailure?> PreviewAsync(string id, CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        cancellationToken.ThrowIfCancellationRequested();
        await _dispatcher.EnsureReadyAsync(cancellationToken);
        var row = await _store.FindRecoveryAsync(_dispatcher.Owner, id, cancellationToken);
        return row is null ? null : OutboxFailure.Inspect(row, id);
    }

    /// <summary>Make a quarantine eligible for the worker. Repeating the same request succeeds without another write.</summary>
    public async Task<bool> ResumeAsync(string id, Guid revision, Guid operationId, string reason,
        CancellationToken cancellationToken = default)
    {
        if (revision == Guid.Empty)
        {
            throw new ArgumentException("A revision is required.", nameof(revision));
        }
        if (operationId == Guid.Empty)
        {
            throw new ArgumentException("An operation ID is required.", nameof(operationId));
        }
        if (reason is not { Length: <= 256 } || !MessageMetadata.IsValidIdentifier(reason))
        {
            throw new ArgumentException("Provide a single-line reason of at most 256 characters.", nameof(reason));
        }

        var failure = await PreviewAsync(id, cancellationToken);
        bool Matches(OutboxResume resume) => resume.Revision == revision && resume.Reason == reason;
        if (failure?.Resumes.FirstOrDefault(r => r.OperationId == operationId) is { } prior)
        {
            return Matches(prior);
        }
        if (failure is null || !failure.CanResume || failure.Revision != revision)
        {
            return false;
        }

        failure.Resume(operationId, reason, _dispatcher.Clock.GetUtcNow());
        if (await _store.TryResumeAsync(_dispatcher.Owner, id, revision, JsonSerializer.Serialize(failure), cancellationToken))
        {
            return true;
        }

        // A racing copy of this exact request can have won the conditional write.
        var latest = await PreviewAsync(id, cancellationToken);
        return latest?.Resumes.Any(r => r.OperationId == operationId && Matches(r)) == true;
    }

    private static void ValidateId(string id)
    {
        if (id is not { Length: <= 64 } || !MessageMetadata.IsValidIdentifier(id))
        {
            throw new ArgumentException("Invalid receipt ID.", nameof(id));
        }
    }
}
