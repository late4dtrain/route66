using System.Security.Cryptography;
using System.Text.Json;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;

namespace Late4dTrain.Route66.Recovery;

/// <summary>Operator view. Payloads, trace headers and exception text stay out of lists and logs.</summary>
public sealed class RecoverySummary
{
    internal RecoverySummary(RecoveryRow invalid)
    {
        Key = invalid.Key;
        Revision = invalid.Revision;
        Status = invalid.Status;
        EndpointId = string.Empty;
        BodyDigest = string.Empty;
        ErrorCode = "invalid_record";
        BlockedReason = ErrorCode;
        Audit = Array.Empty<RecoveryAudit>();
    }

    internal RecoverySummary(RecoveryRow row, SavedDelivery delivery, string? blocked)
    {
        Key = row.Key;
        Revision = row.Revision;
        Status = row.Status;
        EndpointId = delivery.EndpointId;
        Contract = delivery.Envelope?.Type;
        BodyDigest = delivery.BodyDigest;
        Reference = delivery.Reference;
        FirstFailure = delivery.FirstFailure;
        ErrorCode = delivery.ErrorCode;
        Attempts = delivery.Attempts;
        TotalAttempts = delivery.TotalAttempts;
        Interruptions = delivery.Interruptions;
        BlockedReason = blocked;
        AvailableAt = row.Status == RecoveryStatus.Quarantined ? null : new DateTimeOffset(row.AvailableAt, TimeSpan.Zero);
        Audit = delivery.Audit.AsReadOnly();
    }

    public string Key { get; }
    public string Revision { get; }
    public RecoveryStatus Status { get; }
    public string EndpointId { get; }
    public string? Contract { get; }
    public string BodyDigest { get; }
    public string? Reference { get; }
    public DateTimeOffset? FirstFailure { get; }
    public string ErrorCode { get; }
    public int Attempts { get; }
    public int TotalAttempts { get; }
    public int Interruptions { get; }
    public DateTimeOffset? AvailableAt { get; }
    public string? BlockedReason { get; }
    public bool CanResume => Status == RecoveryStatus.Quarantined && BlockedReason is null;
    public IReadOnlyList<RecoveryAudit> Audit { get; }
}

public sealed class RecoveryAudit
{
    public RecoveryAudit(string operationId, string reason, string previousRevision, string revision, DateTimeOffset resumedAt,
        int attempts, string errorCode)
    {
        OperationId = operationId;
        Reason = reason;
        PreviousRevision = previousRevision;
        Revision = revision;
        ResumedAt = resumedAt;
        Attempts = attempts;
        ErrorCode = errorCode;
    }

    public string OperationId { get; }
    /// <summary>Stable actor ID when the resume was authorised through a management endpoint.</summary>
    [System.Text.Json.Serialization.JsonInclude]
    public string? OperatorId { get; internal set; }
    public string Reason { get; }
    public string PreviousRevision { get; }
    public string Revision { get; }
    public DateTimeOffset ResumedAt { get; }
    public int Attempts { get; }
    public string ErrorCode { get; }
}

internal sealed class SavedDelivery
{
    public int Version { get; set; }
    public string EndpointId { get; set; } = null!;
    public string Binding { get; set; } = null!;
    public string Consumer { get; set; } = null!;
    public MessageEnvelope? Envelope { get; set; }
    public byte[]? UnreadableBody { get; set; }
    public string? Reference { get; set; }
    public string BodyDigest { get; set; } = null!;
    public string? MetadataDigest { get; set; }
    public DateTimeOffset FirstFailure { get; set; }
    public DateTimeOffset BudgetStart { get; set; }
    public string ErrorCode { get; set; } = null!;
    public int Attempts { get; set; }
    public int TotalAttempts { get; set; }
    public int Interruptions { get; set; }
    public long Fence { get; set; }
    public bool Conflict { get; set; }
    public List<RecoveryAudit> Audit { get; set; } = new();

    internal static string Hash(params string?[] tuple)
        => DeliveryIdentity.ConsumerKey(JsonSerializer.Serialize(tuple));

    internal static string KeyFor(string consumer, string endpoint, MessageEnvelope envelope) =>
        Hash("delivery:v1", consumer, endpoint, envelope.Source, envelope.Id);

    internal static bool HasRequiredMetadata(MessageEnvelope message) =>
        message.HasValidIdentity() && !string.IsNullOrEmpty(message.Type) && message.DataContentType is not null;

    internal static string Digest(ReadOnlyMemory<byte> body)
    {
        using var hash = SHA256.Create();
        return BitConverter.ToString(hash.ComputeHash(body.ToArray())).Replace("-", string.Empty);
    }

    internal string Key
    {
        get
        {
            if (Envelope is null) return Hash("unreadable:v1", Consumer, EndpointId, Binding, Reference!, BodyDigest);
            var key = KeyFor(Consumer, EndpointId, Envelope);
            if (!Conflict) return key;
            var conflict = Hash("conflict:v1", key, Binding, Envelope.Type, Envelope.DataContentType,
                Envelope.CorrelationId, Envelope.CausationId, BodyDigest);
            return MetadataDigest is null ? conflict : Hash("conflict:v2", conflict, MetadataDigest);
        }
    }

    internal static string? MetadataHash(MessageEnvelope input)
    {
        var metadata = input.Event;
        if (metadata.Subject is null && metadata.Schema is null && metadata.StreamKey is null && metadata.Extensions.Count == 0)
            return null;
        return Hash("attributes:v1", metadata.Subject, metadata.Schema, metadata.StreamKey,
            metadata.Sequence?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            JsonSerializer.Serialize(metadata.Extensions.OrderBy(x => x.Key, StringComparer.Ordinal)));
    }

    // Time and trace headers may be supplied afresh by the transport on redelivery.
    internal bool Matches(BrokerEndpoint endpoint, MessageEnvelope input) =>
        Envelope is { } saved && Binding == endpoint.Binding && EndpointId == endpoint.Id &&
        saved.Id == input.Id && saved.Source == input.Source && saved.Type == input.Type &&
        saved.CorrelationId == input.CorrelationId && saved.CausationId == input.CausationId &&
        saved.DataContentType == input.DataContentType && BodyDigest == Digest(input.Data) &&
        MetadataDigest == MetadataHash(endpoint.Processor.ForStorage(input));

    internal RecoveryRow Row(RecoveryStatus status, long availableAt, string? revision = null) =>
        new(DeliveryIdentity.ConsumerKey(Consumer), Key, revision ?? Guid.NewGuid().ToString("N"), status,
            availableAt, JsonSerializer.Serialize(this), EndpointId);

    internal static SavedDelivery Read(RecoveryRow row)
    {
        SavedDelivery? item;
        try
        {
            item = JsonSerializer.Deserialize<SavedDelivery>(row.Document);
        }
        catch (ArgumentException error)
        {
            // Invalid UTF-16 in a text column fails before the JSON reader runs.
            throw new JsonException("Invalid recovery document encoding.", error);
        }
        if (row.Status is not (RecoveryStatus.Pending or RecoveryStatus.Leased or RecoveryStatus.Completed or RecoveryStatus.Quarantined) ||
            row.AvailableAt < 0 || row.AvailableAt > DateTime.MaxValue.Ticks || string.IsNullOrWhiteSpace(row.Revision) ||
            item is null || item.Version != 1 || string.IsNullOrWhiteSpace(item.EndpointId) ||
            row.EndpointId.Length > 0 && row.EndpointId != item.EndpointId ||
            string.IsNullOrWhiteSpace(item.Binding) || string.IsNullOrWhiteSpace(item.Consumer) ||
            item.Audit is null || item.Audit.Exists(x => x is null || string.IsNullOrEmpty(x.OperationId)) ||
            item.Audit.Select(x => x.OperationId).Distinct(StringComparer.Ordinal).Count() != item.Audit.Count ||
            item.FirstFailure == default || item.BudgetStart < item.FirstFailure || item.Attempts < 0 ||
            item.TotalAttempts < item.Attempts || item.TotalAttempts == int.MaxValue ||
            item.Interruptions is < 0 or int.MaxValue || item.Fence is < 0 or long.MaxValue ||
            string.IsNullOrEmpty(item.ErrorCode) || item.ErrorCode.Length > 64 || item.BodyDigest?.Length != 64 ||
            (item.Envelope is null && (string.IsNullOrWhiteSpace(item.Reference) || item.UnreadableBody is null)) ||
            (item.Envelope is { } message && (!HasRequiredMetadata(message) || message.Event is null ||
                row.Status != RecoveryStatus.Completed && item.MetadataDigest != MetadataHash(message))) ||
            DeliveryIdentity.ConsumerKey(item.Consumer) != row.Owner || item.Key != row.Key ||
            (row.Status != RecoveryStatus.Completed &&
                item.BodyDigest != Digest(item.Envelope?.Data ?? item.UnreadableBody ?? throw new JsonException("Missing payload."))))
        {
            throw new JsonException("Invalid recovery record.");
        }
        return item;
    }
}
