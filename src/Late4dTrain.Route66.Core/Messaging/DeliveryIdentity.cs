using System.Security.Cryptography;
using System.Text;

namespace Late4dTrain.Route66.Messaging;

/// <summary>Stable opaque keys for delivery tracking, independent of payload and correlation.</summary>
public sealed class DeliveryIdentity
{
    private readonly string? _source;
    private readonly string _id;
    private string? _handledKey;
    private string? _storageKey;

    internal DeliveryIdentity(string? source, string id)
    {
        _source = source;
        _id = id;
    }

    public string HandledKey => _source is null ? _id : _handledKey ??= BrokerKey(_source, _id);
    public string StorageKey => _storageKey ??= Hash((_source is null ? "direct:" : "broker:") + HandledKey);
    public static string ConsumerKey(string source) => Hash(source);

    private static string BrokerKey(string source, string id)
    {
        // The length makes separators in either value unambiguous. A fixed-length digest keeps cache keys bounded.
        var identity = FormattableString.Invariant($"{source.Length}:{source}{id}");
        return Hash(identity);
    }

    private static string Hash(string value)
    {
        using var sha256 = SHA256.Create();
        return BitConverter.ToString(sha256.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", string.Empty);
    }
}
