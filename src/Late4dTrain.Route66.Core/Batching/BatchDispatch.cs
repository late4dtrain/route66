using System.Diagnostics;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Batching;

/// <summary>Preflight all items before starting the first send. Report progress sequentially.</summary>
public interface IBatchTransport
{
    Task SendBatchAsync<T>(BatchDispatch<T> batch, CancellationToken token) where T : IMessage;
}

public sealed class BatchDispatch<T> where T : IMessage
{
    private readonly BatchItem<T>[] _items;
    private readonly BatchStatus[] _states;
    private int _encodedBytes;

    internal BatchDispatch(IReadOnlyList<BatchItem<T>> items, BatchLimits limits)
    {
        if (items is null) throw new ArgumentNullException(nameof(items));
        var count = items.Count;
        if (count <= 0 || count > limits.MaxItems) throw new ArgumentOutOfRangeException(nameof(items));
        MaxBytes = limits.MaxBytes;
        _items = new BatchItem<T>[count];
        _states = new BatchStatus[count];
        var identities = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var item = items[i] ?? throw new ArgumentException("Missing batch item.", nameof(items));
            var metadata = item.Metadata;
            if (!Valid(metadata.MessageId) || !Valid(metadata.CorrelationId) ||
                (metadata.CausationId is { } cause && !Valid(cause)) || metadata.Event is null ||
                !identities.Add(metadata.MessageId))
                throw new ArgumentException("Invalid metadata or duplicate message ID.", nameof(items));
            _items[i] = item;
        }

        static bool Valid(string id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 1024 &&
            DeliveryIdentity.IsUnicode(id) && !id.Any(char.IsControl);
    }

    public int Count => _items.Length;
    public int MaxBytes { get; }
    public BatchItem<T> this[int index] => _items[index];
    internal bool Started { get; private set; }

    public async Task<MessageEnvelope> CreateEnvelopeAsync(int index, MessageEnvelopeFactory factory,
        IMessageSerializer serializer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var identity = MessageScope.BeginSendingAs(_items[index].Metadata);
        using var activity = Route66Telemetry.ActivitySource.StartActivity("create " + factory.TypeNames.Get(typeof(T)), ActivityKind.Producer);
        var envelope = await factory.CreateAsync(_items[index].Message, serializer, token).ConfigureAwait(false);
        activity?.SetTag(MessagingTags.MessageId, envelope.Id);
        activity?.SetTag(MessagingTags.ConversationId, envelope.CorrelationId);
        return envelope;
    }

    public void AddEncodedBytes(long bytes)
    {
        if (Started) throw new InvalidOperationException("Complete batch preflight before sending.");
        if (bytes < 0 || bytes > MaxBytes - _encodedBytes)
            throw new ArgumentOutOfRangeException(nameof(bytes), "The encoded batch exceeds its byte limit.");
        _encodedBytes += (int)bytes;
    }

    /// <summary>Call immediately before handing an item or group to the broker.</summary>
    public void BeginSend(int index)
    {
        if (_states[index] != BatchStatus.Unattempted) throw new InvalidOperationException("Item already attempted.");
        _states[index] = BatchStatus.Unknown;
        Started = true;
    }

    public void Confirm(int index) => Finish(index, BatchStatus.Confirmed);
    public void Fail(int index) => Finish(index, BatchStatus.Failed);

    private void Finish(int index, BatchStatus status)
    {
        if (_states[index] != BatchStatus.Unknown) throw new InvalidOperationException("No outstanding send for this item.");
        _states[index] = status;
    }

    internal IReadOnlyList<BatchOutcome> Results(Exception? error = null) =>
        Array.AsReadOnly(_items.Select((item, i) => new BatchOutcome(i, item.Metadata, _states[i],
            _states[i] == BatchStatus.Confirmed ? null : error)).ToArray());
}
