namespace Late4dTrain.Route66.Recovery;

public enum RecoveryStatus { Pending, Leased, Completed, Quarantined }

public enum RecoveryScan { All, Due, Expired }

/// <summary>Page entries contain metadata only, so a scan never buffers a page of message bodies.</summary>
public class RecoveryIndex
{
    public RecoveryIndex(string owner, string key, string revision, RecoveryStatus status, long availableAt)
    {
        Owner = owner;
        Key = key;
        Revision = revision;
        Status = status;
        AvailableAt = availableAt;
    }

    public string Owner { get; }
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
        : base(owner, key, revision, status, availableAt) => Document = document;

    public string Document { get; }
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
