using System.Text.Json.Serialization;

namespace Late4dTrain.Route66.Recovery;

public enum RecoveryStatus { Pending, Leased, Completed, Quarantined }

public enum RecoveryScan { All, Due, Expired }

/// <summary>Page entries contain metadata only, so a scan never buffers a page of message bodies.</summary>
public class RecoveryIndex
{
    public RecoveryIndex(string owner, string key, string revision, RecoveryStatus status, long availableAt)
        : this(owner, key, revision, status, availableAt, string.Empty) { }

    [JsonConstructor]
    public RecoveryIndex(string owner, string key, string revision, RecoveryStatus status, long availableAt, string endpointId)
    {
        Owner = owner;
        Key = key;
        Revision = revision;
        Status = status;
        AvailableAt = availableAt;
        EndpointId = endpointId ?? throw new ArgumentNullException(nameof(endpointId));
    }

    public string Owner { get; }
    /// <summary>Trusted receiver ID copied from the dispatcher. Empty means no scoped projection is available.</summary>
    public string EndpointId { get; }
    public string Key { get; }
    public string Revision { get; }
    public RecoveryStatus Status { get; }
    /// <summary>UTC ticks until the next claim, lease expiry or completion expiry according to status.</summary>
    public long AvailableAt { get; }
}

/// <summary>Persistence boundary. Treat the document as sensitive opaque data. Every write uses a new revision.</summary>
public sealed class RecoveryRow : RecoveryIndex
{
    public RecoveryRow(string owner, string key, string revision, RecoveryStatus status, long availableAt, string document)
        : this(owner, key, revision, status, availableAt, document, string.Empty) { }

    [JsonConstructor]
    public RecoveryRow(string owner, string key, string revision, RecoveryStatus status, long availableAt,
        string document, string endpointId)
        : base(owner, key, revision, status, availableAt, endpointId) => Document = document;

    public string Document { get; }
}

/// <summary>Optional indexed administration. Return at most limit quarantined metadata rows in ordinal key
/// order after the exclusive key. Apply owner, endpoint and canonical key (64 uppercase hex characters)
/// predicates before limiting the result so an unusable key cannot block later work.</summary>
public interface IRecoveryEndpointQuery
{
    Task<IReadOnlyList<RecoveryIndex>> ScanQuarantinedAsync(string owner, string endpointId, string? after,
        int limit, CancellationToken token);

    /// <summary>Apply owner, endpoint and key before loading a document. A supplied revision also requires
    /// the record to still be quarantined at exactly that revision.</summary>
    Task<RecoveryRow?> FindEndpointAsync(string owner, string endpointId, string key, string? quarantineRevision,
        CancellationToken token);
}

/// <summary>All operations must use authoritative reads and acknowledged writes. Return false only for a failed condition.</summary>
public interface IRecoveryStore
{
    bool IsDurable { get; }
    Task InitializeAsync(CancellationToken token);
    Task<RecoveryRow?> FindAsync(string owner, string key, CancellationToken token);
    /// <summary>Insert if expectedRevision is null. Otherwise replace only the exact owner/key/revision.
    /// A lease cutoff additionally requires a leased record expiring strictly after that UTC tick.</summary>
    Task<bool> TryWriteAsync(RecoveryRow row, string? expectedRevision, long? leaseCutoff, CancellationToken token);
    /// <summary>All is ordered by ordinal key after the exclusive cursor. Due and Expired use time then key.</summary>
    Task<IReadOnlyList<RecoveryIndex>> ScanAsync(string owner, RecoveryScan scan, long now, string? after, int limit, CancellationToken token);
    Task<bool> TryPurgeAsync(string owner, string key, string revision, long now, CancellationToken token);
}
