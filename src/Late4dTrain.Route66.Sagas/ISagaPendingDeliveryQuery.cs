using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Late4dTrain.Route66.Sagas;

/// <summary>
/// Optional lookup for an <see cref="ISagaStateStore"/> that can locate pending sends for one incoming delivery.
/// A store decorator can forward this lookup to its wrapped store.
/// </summary>
public interface ISagaPendingDeliveryQuery
{
    /// <summary>
    /// Find candidate saga keys for duplicate recovery, without applying the hosted resender's age or page limits.
    /// Include records whose first pending message matches the receipt and legacy batches missing that field.
    /// Include terminal records with pending sends even when their state is null.
    /// </summary>
    /// <param name="sagaName">The registered saga name, matched using ordinal equality.</param>
    /// <param name="receiptId">The opaque incoming delivery identity stored as InputReceipt on pending messages.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>
    /// Distinct keys for the named saga whose pending messages may match the receipt.
    /// The result may include false positives. Route66 reloads each candidate and checks its owner and
    /// pending messages before sending. Return an empty list when no candidates exist.
    /// </returns>
    Task<IReadOnlyList<string>> FindPendingKeysAsync(
        string sagaName, string receiptId, CancellationToken cancellationToken = default);
}
