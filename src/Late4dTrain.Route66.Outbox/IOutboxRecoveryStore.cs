namespace Late4dTrain.Route66.Outbox;

/// <summary>Storage identity and quarantine marker read independently of the opaque recovery data.</summary>
public sealed class OutboxRecoveryRow
{
    public OutboxRecoveryRow(string id, Guid? quarantineRevision, string? recoveryData)
    {
        Id = id;
        QuarantineRevision = quarantineRevision;
        RecoveryData = recoveryData;
    }

    public string Id { get; }
    public Guid? QuarantineRevision { get; }
    public string? RecoveryData { get; }
}

/// <summary>Optional durable failure handling. All recovery data is opaque to the store.</summary>
public interface IOutboxRecoveryStore : IOutboxStore
{
    /// <summary>
    /// Check the lease, expiry and current cursor, then save failure metadata and release the lease atomically.
    /// A quarantine revision excludes this batch from every claim, cancellation and purge until resumed.
    /// The batch's original NextIndex can be lower than the current cursor after successful checkpoints.
    /// </summary>
    Task<bool> TryFailAsync(OutboxBatch batch, int cursor, string recoveryData, Guid? quarantineRevision,
        TimeSpan retryDelay, CancellationToken token);

    /// <summary>Return quarantined recovery data in ascending receipt ID order, excluding afterId.</summary>
    Task<IReadOnlyList<OutboxRecoveryRow>> ListQuarantinedAsync(string owner, string? afterId, int count, CancellationToken token);

    /// <summary>Read the latest failure and resume history, including completed batches until expiry.</summary>
    Task<OutboxRecoveryRow?> FindRecoveryAsync(string owner, string id, CancellationToken token);

    /// <summary>Atomically save the audit and make a matching quarantine eligible without changing its payload or cursor.</summary>
    Task<bool> TryResumeAsync(string owner, string id, Guid revision, string recoveryData, CancellationToken token);
}
