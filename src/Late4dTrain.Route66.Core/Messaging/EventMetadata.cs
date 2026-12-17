using System.Collections.ObjectModel;
using System.Text;
using Late4dTrain.Route66.Receiving;

namespace Late4dTrain.Route66.Messaging;

/// <summary>The optional metadata surface on library-provided handler contexts.</summary>
public interface IMessageMetadataContext
{
    MessageMetadata Metadata { get; }
}

/// <summary>Occurrence time is unknown when the producer supplied no time. Extensions are bounded UTF-8 strings.</summary>
public sealed class EventMetadata
{
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "id", "source", "type", "specversion", "time", "data", "datacontenttype", "subject", "dataschema",
        "correlationid", "causationid", "traceparent", "tracestate", "streamkey", "sequence",
        "endpoint", "recoveryendpoint", "route66endpoint", "partitionkey"
    };

    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly IReadOnlyDictionary<string, string> Empty =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>());

    public EventMetadata(DateTimeOffset? occurredAt = null, string? subject = null, string? schema = null,
        IReadOnlyDictionary<string, string>? extensions = null, string? streamKey = null, long? sequence = null)
    {
        OccurredAt = occurredAt;
        Subject = Check(subject, nameof(subject), 512);
        Schema = Check(schema, nameof(schema), 1024);
        StreamKey = Check(streamKey, nameof(streamKey), 128);
        if ((streamKey is null) != (sequence is null) || sequence is <= 0)
            throw new ArgumentException("A stream requires both a key and a positive sequence.");
        Sequence = sequence;
        Extensions = Empty;
        if (extensions is not { Count: > 0 }) return;

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var size = 0;
        foreach (var pair in extensions)
        {
            ValidateName(pair.Key);
            if (pair.Value is null || pair.Value.Any(char.IsControl) || pair.Value.Length > 1024 ||
                (size += pair.Key.Length + Utf8.GetByteCount(pair.Value)) > 4096 || values.Count >= 16)
                throw new ArgumentException("Invalid extension value or metadata budget exceeded.", nameof(extensions));
            values.Add(pair.Key, pair.Value);
        }
        Extensions = new ReadOnlyDictionary<string, string>(values);
    }

    public DateTimeOffset? OccurredAt { get; }
    public string? Subject { get; }
    public string? Schema { get; }
    public IReadOnlyDictionary<string, string> Extensions { get; }
    public string? StreamKey { get; }
    public long? Sequence { get; }

    public EventMetadata WithOccurrence(DateTimeOffset? time) =>
        new(time, Subject, Schema, Extensions, StreamKey, Sequence);

    internal EventMetadata Overlay(EventMetadata saved) =>
        new(OccurredAt ?? saved.OccurredAt, Subject ?? saved.Subject, Schema ?? saved.Schema,
            Inherit(saved.Extensions).Extensions, StreamKey ?? saved.StreamKey, Sequence ?? saved.Sequence);

    internal EventMetadata Inherit(IReadOnlyDictionary<string, string>? inherited)
    {
        if (inherited is not { Count: > 0 }) return this;
        var values = new Dictionary<string, string>(inherited, StringComparer.Ordinal);
        foreach (var pair in Extensions) values[pair.Key] = pair.Value;
        return new EventMetadata(OccurredAt, Subject, Schema, values, StreamKey, Sequence);
    }

    internal static void ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 20 || Reserved.Contains(name) ||
            name.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9')))
            throw new ArgumentException("Use an unreserved lower-case alphanumeric extension name.", nameof(name));
    }

    internal static bool IsReserved(string name) => Reserved.Contains(name);

    internal static string? Check(string? value, string field, int maxBytes)
    {
        if (value is not null && (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) ||
            value.Length > maxBytes || Utf8.GetByteCount(value) > maxBytes))
            throw new ArgumentException("Invalid or oversized event metadata.", field);
        return value;
    }

    internal EventMetadata Select(IEnumerable<string> names)
    {
        if (Extensions.Count == 0) return this;
        var selected = names.Where(Extensions.ContainsKey).ToDictionary(k => k, k => Extensions[k]);
        return new EventMetadata(OccurredAt, Subject, Schema, selected, StreamKey, Sequence);
    }
}

/// <summary>Run against the projection's locked sequence inside its enlisted transaction.</summary>
public static class EventOrder
{
    public static bool Check(long currentSequence, long sequence)
    {
        if (currentSequence < 0) throw new ArgumentOutOfRangeException(nameof(currentSequence));
        if (sequence < 1) throw new ArgumentOutOfRangeException(nameof(sequence));
        if (sequence <= currentSequence)
        {
            if (Execution.DeliveryInfo.Current is { } delivery)
                delivery.Metrics?.RecordSkipped(delivery.Contract, "stale");
            return false;
        }
        if (sequence != currentSequence + 1) throw new DeferDeliveryException("sequence_gap");
        return true;
    }
}
