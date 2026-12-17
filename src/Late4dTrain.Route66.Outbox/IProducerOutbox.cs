using System.Data.Common;
using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.Outbox;

/// <summary>One application operation, identified by a stable key and a fingerprint of its immutable request.</summary>
public interface IProducerOutbox
{
    Task<ProducerResult> ExecuteAsync(string key, string fingerprint,
        Func<IOutboxWriter, CancellationToken, Task> callback, CancellationToken cancellationToken = default);

    /// <summary>Provider extension point. The caller must roll back on any error, including duplicate reservations.</summary>
    Task<ProducerResult> StageInTransactionAsync(object transaction, string key, string fingerprint,
        Func<IOutboxWriter, CancellationToken, Task> callback, CancellationToken cancellationToken = default);

    /// <summary>Read a confirmed operation without replaying the callback. Absence alone does not prove rollback.</summary>
    Task<ProducerResult?> FindAsync(string key, string fingerprint, CancellationToken cancellationToken = default);

    Task<bool> CancelAsync(OutboxScheduleHandle handle, CancellationToken cancellationToken = default);
}

public static class RelationalProducerExtensions
{
    /// <summary>Stage on an open transaction. The caller owns commit, rollback and disposal.</summary>
    public static Task<ProducerResult> StageAsync(this IProducerOutbox producer, DbTransaction transaction,
        string key, string fingerprint, Func<IOutboxWriter, CancellationToken, Task> callback, CancellationToken cancellationToken = default) =>
        producer.StageInTransactionAsync(transaction, key, fingerprint, callback, cancellationToken);
}

public interface IOutboxScheduler
{
    Task<OutboxScheduleHandle> ScheduleSendAsync<T>(T message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where T : ICommand;
    Task<OutboxScheduleHandle> ScheduleSendAsync<T>(T message, TimeSpan delay, CancellationToken cancellationToken = default) where T : ICommand;
    Task<OutboxScheduleHandle> SchedulePublishAsync<T>(T message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default,
        DateTimeOffset? occurredAt = null) where T : IEvent;
    Task<OutboxScheduleHandle> SchedulePublishAsync<T>(T message, TimeSpan delay, CancellationToken cancellationToken = default,
        DateTimeOffset? occurredAt = null) where T : IEvent;
    /// <summary>Cancel within this transaction. The cancellation becomes visible at commit.</summary>
    Task<bool> CancelAsync(OutboxScheduleHandle handle, CancellationToken cancellationToken = default);
}

/// <summary>Valid only in the producer callback. Use GetRequired for the active provider session.</summary>
public interface IOutboxWriter : IOutboxScheduler, IOutboxSessionAccessor
{
    Task SendAsync<T>(T message, CancellationToken cancellationToken = default) where T : ICommand;
    Task PublishAsync<T>(T message, CancellationToken cancellationToken = default, DateTimeOffset? occurredAt = null) where T : IEvent;
}

public enum ProducerStatus { Committed, AlreadyCommitted, Staged }

public sealed class ProducerResult
{
    internal ProducerResult(ProducerStatus status, string[] messageIds, OutboxScheduleHandle[] schedules)
    {
        Status = status;
        MessageIds = Array.AsReadOnly(messageIds);
        Schedules = Array.AsReadOnly(schedules);
    }

    public ProducerStatus Status { get; }
    /// <summary>Includes scheduled messages in capture order.</summary>
    public IReadOnlyList<string> MessageIds { get; }
    public IReadOnlyList<OutboxScheduleHandle> Schedules { get; }
}

/// <summary>Persist the opaque ID to cancel the schedule later through the same application owner.</summary>
public sealed class OutboxScheduleHandle : IEquatable<OutboxScheduleHandle>
{
    public OutboxScheduleHandle(string id)
    {
        if (id is null || id.Length != 64 || id.Any(c => !(c is >= 'A' and <= 'F' or >= '0' and <= '9')))
        {
            throw new ArgumentException("Invalid outbox schedule ID.", nameof(id));
        }
        Id = id;
    }

    public string Id { get; }
    public bool Equals(OutboxScheduleHandle? other) => Id == other?.Id;
    public override bool Equals(object? obj) => Equals(obj as OutboxScheduleHandle);
    public override int GetHashCode() => Id.GetHashCode();
}

public sealed class ProducerConflictException : InvalidOperationException
{
    public ProducerConflictException() : base("The operation key is already reserved or committed. Roll back any caller transaction and check the committed fingerprint.") { }
}

public sealed class ProducerCommitIndeterminateException : Exception
{
    public ProducerCommitIndeterminateException(Exception? inner = null)
        : base("The operation's commit could not be verified. Look up the same key and fingerprint before retrying.", inner) { }
}
