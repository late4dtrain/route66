using System.Security.Cryptography;
using System.Text;

namespace Late4dTrain.Route66.Messaging;

/// <summary>Stable opaque keys for delivery tracking, independent of payload and correlation.</summary>
public sealed class DeliveryIdentity
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly string? _source;
    private readonly string _id;
    private readonly string? _endpoint;
    private string? _handledKey;
    private string? _storageKey;

    internal DeliveryIdentity(string? source, string id, string? endpoint = null)
    {
        _source = source;
        _id = id;
        _endpoint = endpoint;
    }

    public string HandledKey => _source is null ? _id : _handledKey ??= _endpoint is null
        ? BrokerKey(_source, _id)
        : Hash(FormattableString.Invariant($"endpoint:v1:{_endpoint.Length}:{_endpoint}{_source.Length}:{_source}{_id.Length}:{_id}"));
    public string StorageKey => _storageKey ??= Hash((_source is null ? "direct:" : "broker:") + HandledKey);
    public static string ConsumerKey(string source) => Hash(source);

    /// <summary>Compute a receipt key for reconciliation using the original producer identity.</summary>
    public static DeliveryIdentity ForBroker(string source, string id, string? endpoint = null)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (!IsUnicode(source)) throw new ArgumentException("Invalid producer source.", nameof(source));
        if (!MessageMetadata.IsValidIdentifier(id)) throw new ArgumentException("Invalid producer message ID.", nameof(id));
        if (endpoint is not null) Receiving.EventEndpoint.ValidateName(endpoint);
        return new DeliveryIdentity(source, id, endpoint);
    }

    // Replacement encoding would collapse distinct malformed values into the same receipt key.
    internal static bool IsUnicode(string? text)
    {
        if (text is null) return false;
        try
        {
            StrictUtf8.GetByteCount(text);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private static string BrokerKey(string source, string id)
    {
        // The length makes separators in either value unambiguous. A fixed-length digest keeps cache keys bounded.
        var identity = FormattableString.Invariant($"{source.Length}:{source}{id}");
        return Hash(identity);
    }

    private static string Hash(string value)
    {
        using var sha256 = SHA256.Create();
        try
        {
            return BitConverter.ToString(sha256.ComputeHash(StrictUtf8.GetBytes(value))).Replace("-", string.Empty);
        }
        catch (EncoderFallbackException error)
        {
            throw new ArgumentException("A storage key requires well-formed Unicode.", nameof(value), error);
        }
    }
}
