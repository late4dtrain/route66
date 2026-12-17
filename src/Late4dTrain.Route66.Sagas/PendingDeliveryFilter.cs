using System;

namespace Late4dTrain.Route66.Sagas;

/// <summary>Conservative candidate selection for providers storing pending saga sends as JSON text.</summary>
public static class PendingDeliveryFilter
{
    // Text stores preserve the serializer's leading envelope field. Keep anything
    // else as a candidate, including legacy messages with InputReceipt in their body.
    /// <summary>Leading text of a batch with an explicit incoming delivery identifier.</summary>
    public static string Prefix { get; } = "[{\"InputReceipt\":\"";

    /// <summary>Keep possible matches, including legacy batches. The runtime verifies ownership and the exact prefix.</summary>
    public static bool MayMatch(string? messages, string receiptId) =>
        messages is not null && (!messages.StartsWith(Prefix, StringComparison.Ordinal)
            || messages.Contains(receiptId, StringComparison.Ordinal));
}
