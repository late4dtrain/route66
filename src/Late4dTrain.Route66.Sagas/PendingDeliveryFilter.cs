using System;

namespace Late4dTrain.Route66.Sagas;

internal static class PendingDeliveryFilter
{
    // Text stores preserve the serializer's leading envelope field. Keep anything
    // else as a candidate, including legacy messages with InputReceipt in their body.
    public const string Prefix = "[{\"InputReceipt\":\"";

    public static bool MayMatch(string? messages, string receiptId) =>
        messages is not null && (!messages.StartsWith(Prefix, StringComparison.Ordinal)
            || messages.Contains(receiptId, StringComparison.Ordinal));
}
