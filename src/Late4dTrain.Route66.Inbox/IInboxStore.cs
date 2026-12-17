using System.Data.Common;

namespace Late4dTrain.Route66.Inbox;

/// <summary>Optional read-only counts and expiry time using the store's own purge clock.</summary>
public interface IInboxWorkQuery
{
    Task<Diagnostics.WorkSample> ReadWorkAsync(string owner, TimeSpan retention, CancellationToken token);
}

/// <summary>Assign both properties to business commands. Route66 owns the connection and transaction.</summary>
public interface IInboxSession
{
    DbConnection Connection { get; }
    DbTransaction Transaction { get; }
}

/// <summary>Commits the incoming receipt and enlisted writes together. Disposing without commit rolls back both.</summary>
public interface IInboxTransaction : IAsyncDisposable
{
    Task CommitAsync(CancellationToken token);
}

/// <summary>Transactional receipts shared by the application's replicas. Owner and ID are opaque 64-character keys.</summary>
public interface IInboxStore
{
    Task InitializeAsync(CancellationToken token);

    /// <summary>Reserve the delivery atomically. Return null only when this owner has committed the same ID.</summary>
    Task<IInboxTransaction?> BeginAsync(string owner, string id, CancellationToken token);

    /// <summary>Remove a bounded number of expired, committed receipts belonging to this application.</summary>
    Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token);
}

/// <summary>Read-only historical lookup. Include committed pending work without reserving or extending retention.</summary>
public interface IInboxReceiptLookup
{
    Task<bool> IsCommittedAsync(string owner, string id, CancellationToken token);
}

/// <summary>For provider-specific proxies. Only available during an enrolled callback.</summary>
public interface IInboxSessionAccessor
{
    T GetRequired<T>() where T : class;
}
