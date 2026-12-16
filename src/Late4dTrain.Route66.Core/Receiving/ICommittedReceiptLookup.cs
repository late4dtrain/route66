namespace Late4dTrain.Route66.Receiving;

/// <summary>
/// Optional read-only lookup for inbox and outbox stores. When only a saga
/// remains registered, a receipt written by an earlier subscriber group can
/// still protect a replacement saga from a duplicate lifecycle operation.
/// </summary>
public interface ICommittedReceiptLookup
{
    /// <summary>
    /// Return true for an existing committed receipt, including an outbox batch
    /// awaiting dispatch. Never reserve the identity or extend its retention.
    /// </summary>
    Task<bool> IsCommittedAsync(string owner, string id, CancellationToken token);
}
