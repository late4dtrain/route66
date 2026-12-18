using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Late4dTrain.Route66.Sagas;

// Engine metadata shares the handled-ID column so a step commits it with the state and outbox.
// The instance ID survives both version changes and eviction of the original start message.
internal sealed class SagaHistory
{
    public string InstanceId { get; set; } = string.Empty;
    public string Owner { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Endpoint { get; set; }
    public int StateVersion { get; set; } = 1;
    [JsonRequired]
    public List<string> MessageIds { get; set; } = new();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StartReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SagaSendFailure? Failure { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CompletionMarker>? Markers { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SagaResumeAudit>? Resumes { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SagaDeadline>? Deadlines { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SagaDeadlineResume>? DeadlineResumes { get; set; }

    // All timers and housekeeping share the same optimistic record version.
    internal DateTimeOffset? MaintenanceLeaseUntil => Deadlines?.Max(deadline => deadline.LeaseUntil);

    // System.Text.Json also rejects raw unpaired surrogates before parsing the JSON.
    public static bool IsUnreadable(Exception error) =>
        error is JsonException or ArgumentException { InnerException: EncoderFallbackException };

    public static SagaHistory Read(StoredSagaState stored) =>
        Read(stored.HandledMessageIds, stored.UnsentMessages is not null, stored.State is not null);

    internal static SagaHistory Read(string? handledMessageIds, bool pending, bool hasState)
    {
        var json = handledMessageIds ?? throw new JsonException("Missing saga delivery history.");
        SagaHistory? history;
        try
        {
            history = JsonSerializer.Deserialize<SagaHistory>(json);
        }
        catch (ArgumentException error)
        {
            throw new JsonException("Invalid saga history encoding or event metadata.", error);
        }
        if (history is null || string.IsNullOrWhiteSpace(history.InstanceId) || string.IsNullOrWhiteSpace(history.Owner)
            || history.MessageIds is null || history.MessageIds.Count == 0 || history.MessageIds.Exists(string.IsNullOrWhiteSpace))
        {
            throw new JsonException("Invalid saga delivery history.");
        }

        if (history.Failure is { } failure && (failure.Version != 1 || failure.Attempts < 1 ||
            string.IsNullOrWhiteSpace(failure.MessageId) || !pending))
        {
            throw new JsonException("Invalid saga failure metadata.");
        }

        if (history.Deadlines is { } timers &&
            (timers.Exists(deadline => deadline is null || !hasState || !deadline.HasValidMetadata(history.InstanceId)) ||
                timers.Select(d => d.Name).Distinct(StringComparer.Ordinal).Count() != timers.Count) ||
            history.DeadlineResumes is { } decisions &&
            (decisions.Exists(entry => entry is null || !entry.Valid()) ||
                decisions.Select(d => d.OperationId).Distinct(StringComparer.Ordinal).Count() != decisions.Count) ||
            history.Markers?.Exists(marker => marker is null || string.IsNullOrWhiteSpace(marker.InstanceId) ||
                marker.Receipts is not { Length: > 0 } || marker.Receipts.Any(string.IsNullOrWhiteSpace)) == true ||
            history.Resumes?.Exists(entry => entry?.Failure is null || string.IsNullOrWhiteSpace(entry.OperationId)) == true)
        {
            throw new JsonException("Invalid saga deadline, completion marker or resume record.");
        }

        return history;
    }

    public bool BelongsTo(SagaSettings settings, string sagaName)
    {
        var mapping = settings.MappingFor(sagaName);
        // Older workers must not rewrite a future schema when claiming a timer,
        // resuming a quarantine or checkpointing a pending send.
        return Owner == settings.Source && Endpoint == mapping.Endpoint &&
            StateVersion >= 1 && StateVersion <= mapping.StateVersion;
    }

    public void Prune(DateTimeOffset now)
    {
        Markers?.RemoveAll(marker => marker.ExpiresAt <= now);
        Resumes?.RemoveAll(entry => now - entry.At >= TimeSpan.FromDays(7));
        DeadlineResumes?.RemoveAll(entry => now - entry.At >= TimeSpan.FromDays(7));
    }

    public bool Protects(string receipt) =>
        Markers?.Any(marker => marker.Receipts.Contains(receipt)) == true;

    public void Complete(DateTimeOffset now, TimeSpan? retention, bool allowKeyReuse)
    {
        Deadlines = null;
        if (retention is { } duration)
        {
            (Markers ??= new()).Add(new CompletionMarker
            {
                InstanceId = InstanceId,
                Receipts = StartReceipt is null ? MessageIds.ToArray() : MessageIds.Append(StartReceipt).Distinct().ToArray(),
                ExpiresAt = now + duration,
                AllowKeyReuse = allowKeyReuse
            });
        }
    }

    public SagaRecord Record(string? state, string? pending)
    {
        // Do not expire a terminal marker while its last message is still pending.
        DateTimeOffset? due = null;
        if (pending is null && (Deadlines is not null || Markers is not null || Resumes is not null || DeadlineResumes is not null))
        {
            // Park a quarantined timer at the end of the maintenance index. The bounded
            // work projection can still report it without selecting it on every sweep.
            due = (Deadlines?.Select(d => d.QuarantineRevision is null ? d.EligibleAt : DateTimeOffset.MaxValue)
                    ?? Enumerable.Empty<DateTimeOffset>())
                .Concat(Markers?.Select(marker => marker.ExpiresAt) ?? Enumerable.Empty<DateTimeOffset>())
                .Concat(Resumes?.Select(resume => resume.At.AddDays(7)) ?? Enumerable.Empty<DateTimeOffset>())
                .Concat(DeadlineResumes?.Select(resume => resume.At.AddDays(7)) ?? Enumerable.Empty<DateTimeOffset>())
                .Select(value => (DateTimeOffset?)value).Min();
            // A second claim or cleanup write would invalidate a healthy callback.
            // Its final save makes the next eligible timer visible immediately.
            var lease = MaintenanceLeaseUntil;
            if (due < lease) due = lease;
        }
        return new SagaRecord(state, pending, JsonSerializer.Serialize(this), due);
    }

    public void Track(string messageId, SagaSettings settings)
    {
        Owner = settings.Source;
        MessageIds.Add(messageId);
        if (MessageIds.Count > settings.HandledMessageIdsToKeep)
        {
            MessageIds.RemoveRange(0, MessageIds.Count - settings.HandledMessageIdsToKeep);
        }
    }

    public string Remember(string messageId, SagaSettings settings)
    {
        Track(messageId, settings);
        return JsonSerializer.Serialize(this);
    }
}
