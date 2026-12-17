namespace Late4dTrain.Route66.Receiving;

/// <summary>
/// Optional read-only check for committed inbox or outbox receipts before
/// deserializing mixed deliveries. Also protects a replacement saga after
/// the last ordinary subscriber or decorator has been removed.
/// </summary>
public interface ICommittedReceiptLookup
{
    /// <summary>
    /// Return true for an existing committed receipt, including an outbox batch
    /// awaiting dispatch. Never reserve the identity or extend its retention.
    /// </summary>
    Task<bool> IsCommittedAsync(string owner, string id, CancellationToken token);
}
