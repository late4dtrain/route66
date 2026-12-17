using System;
using System.Text;
using System.Text.Json;

namespace Late4dTrain.Route66.Sagas;

/// <summary>Conservative candidate selection for providers storing pending saga sends as JSON text.</summary>
public static class PendingDeliveryFilter
{
    /// <summary>Leading text of a batch with an explicit incoming delivery identifier.</summary>
    public static string Prefix { get; } = "[{\"InputReceipt\":\"";

    /// <summary>Keep possible matches, including legacy batches. The runtime verifies ownership and the exact prefix.</summary>
    public static bool MayMatch(string? messages, string receiptId)
    {
        if (messages is null)
        {
            return false;
        }

        // Route66 writes the digest first and unescaped. Compare only that value,
        // never a receipt in a message body or a later delivery in the same batch.
        if (messages.StartsWith(Prefix, StringComparison.Ordinal))
        {
            var value = messages.AsSpan(Prefix.Length);
            var end = value.IndexOfAny('"', '\\');
            if (end >= 0 && value[end] == '"')
            {
                return value.Slice(0, end).SequenceEqual(receiptId.AsSpan());
            }
        }

        // A store can reformat JSON or escape individual characters. Keep legacy
        // and unreadable batches for the runtime's ownership and history checks.
        try
        {
            using var document = JsonDocument.Parse(messages);
            var batch = document.RootElement;
            return batch.ValueKind != JsonValueKind.Array || batch.GetArrayLength() == 0
                || batch[0].ValueKind != JsonValueKind.Object
                || !batch[0].TryGetProperty("InputReceipt", out var receipt)
                || receipt.ValueKind != JsonValueKind.String || receipt.ValueEquals(receiptId);
        }
        catch (JsonException)
        {
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException { InnerException: EncoderFallbackException })
        {
            // Raw invalid UTF-16 fails during parsing. Escaped surrogates can parse
            // successfully and fail only when the receipt is compared.
            return false;
        }
    }
}
