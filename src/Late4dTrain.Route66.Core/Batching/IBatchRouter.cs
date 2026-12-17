using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Batching;

/// <summary>Immediate, non-atomic top-level sends. Inspect every outcome before retrying.</summary>
public interface IBatchRouter
{
    Task<IReadOnlyList<BatchOutcome>> SendBatchAsync<T>(IReadOnlyList<BatchItem<T>> items,
        BatchLimits? limits = null, CancellationToken cancellationToken = default) where T : ICommand;

    Task<IReadOnlyList<BatchOutcome>> PublishBatchAsync<T>(IReadOnlyList<BatchItem<T>> items,
        BatchLimits? limits = null, CancellationToken cancellationToken = default) where T : IEvent;
}

public sealed class BatchItem<T> where T : IMessage
{
    public BatchItem(T message, MessageMetadata? metadata = null)
    {
        Message = message is null ? throw new ArgumentNullException(nameof(message)) : message;
        Metadata = metadata ?? MessageMetadata.ForNewMessage();
    }

    public T Message { get; }
    public MessageMetadata Metadata { get; }
}

public sealed class BatchLimits
{
    public BatchLimits(int maxItems = 100, int maxBytes = 1024 * 1024)
    {
        if (maxItems is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(maxItems));
        if (maxBytes is < 1 or > 16 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        MaxItems = maxItems;
        MaxBytes = maxBytes;
    }

    public int MaxItems { get; }
    public int MaxBytes { get; }
}

public enum BatchStatus { Unattempted, Unknown, Confirmed, Failed }

public sealed record BatchOutcome(int Index, MessageMetadata Metadata, BatchStatus Status, Exception? Error = null)
{
    public string MessageId => Metadata.MessageId;
}

public sealed class BatchCanceledException : OperationCanceledException
{
    internal BatchCanceledException(IReadOnlyList<BatchOutcome> outcomes, OperationCanceledException error, CancellationToken token)
        : base("Batch cancelled after dispatch began. Inspect outcomes before retrying.", error, token)
        => Outcomes = outcomes;

    public IReadOnlyList<BatchOutcome> Outcomes { get; }
}
