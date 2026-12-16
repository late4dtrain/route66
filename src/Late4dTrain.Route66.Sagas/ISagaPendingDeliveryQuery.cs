using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Late4dTrain.Route66.Sagas;

// Narrow the search to matching pending deliveries and pre-upgrade batches.
// Recovery verifies the current record and its owner before sending anything.
internal interface ISagaPendingDeliveryQuery
{
    Task<IReadOnlyList<string>> FindPendingKeysAsync(string sagaName, string receiptId, CancellationToken cancellationToken);
}
