namespace Late4dTrain.Route66.Outbox;

/// <summary>Optional store capability. The operation is opaque and retained until its last child finishes plus retention.</summary>
public interface IProducerOutboxStore : IOutboxStore
{
    Task<string?> FindOperationAsync(string owner, string id, CancellationToken token);
    Task<bool> CancelAsync(string owner, string id, CancellationToken token);
}

/// <summary>Reserve on the supplied live provider transaction without committing, rolling back or disposing it.</summary>
public interface IBorrowedOutboxStore : IProducerOutboxStore
{
    Task<IOutboxTransaction?> BeginBorrowedAsync(string owner, string id, object transaction, CancellationToken token);
}

public sealed class OutboxSchedule
{
    public OutboxSchedule(string id, string payload, DateTimeOffset dueAt)
    {
        Id = id;
        Payload = payload;
        DueAt = dueAt.ToUniversalTime();
    }

    public string Id { get; }
    public string Payload { get; }
    public DateTimeOffset DueAt { get; }
}
