using System.Data.Common;
using Late4dTrain.Route66.Inbox;
using Late4dTrain.Route66.Outbox;

// Exit terminates this worker without running finally blocks. Only these three
// exit codes are accepted, and only in the matching step of a fault exercise.
internal sealed class InboxFault(IInboxStore store, string mode) : IInboxStore, IInboxReceiptLookup
{
    public Task InitializeAsync(CancellationToken token) => store.InitializeAsync(token);
    public Task<bool> IsCommittedAsync(string owner, string id, CancellationToken token) =>
        ((IInboxReceiptLookup)store).IsCommittedAsync(owner, id, token);
    public Task<int> PurgeAsync(string owner, TimeSpan retention, int count, CancellationToken token) =>
        store.PurgeAsync(owner, retention, count, token);

    public async Task<IInboxTransaction?> BeginAsync(string owner, string id, CancellationToken token)
    {
        var tx = await store.BeginAsync(owner, id, token);
        return tx is null ? null : new Attempt(tx, mode);
    }

    private sealed class Attempt(IInboxTransaction tx, string mode) : IInboxTransaction, IInboxSession
    {
        public DbConnection Connection => ((IInboxSession)tx).Connection;
        public DbTransaction Transaction => ((IInboxSession)tx).Transaction;
        public ValueTask DisposeAsync() => tx.DisposeAsync();
        public async Task CommitAsync(CancellationToken token)
        {
            if (mode == "before") Environment.Exit(81);
            await tx.CommitAsync(token);
            if (mode == "after") Environment.Exit(82);
        }
    }
}

internal sealed class ExitBeforeCheckpoint(IProducerOutboxStore store) : IProducerOutboxStore
{
    public Task<bool> AdvanceAsync(OutboxBatch batch, int nextIndex, bool completed, CancellationToken token)
    {
        // A successful mandatory publish has already returned to the dispatcher.
        Environment.Exit(83);
        throw new InvalidOperationException();
    }

    public Task InitializeAsync(CancellationToken token) => store.InitializeAsync(token);
    public Task<IOutboxTransaction?> BeginAsync(string owner, string id, CancellationToken token) =>
        store.BeginAsync(owner, id, token);
    public Task<string?> FindOperationAsync(string owner, string id, CancellationToken token) =>
        store.FindOperationAsync(owner, id, token);
    public Task<bool> CancelAsync(string owner, string id, CancellationToken token) =>
        store.CancelAsync(owner, id, token);
    public Task<OutboxBatch?> ClaimAsync(string owner, string? id, TimeSpan duration, CancellationToken token) =>
        store.ClaimAsync(owner, id, duration, token);
    public Task DeferAsync(OutboxBatch batch, TimeSpan delay, CancellationToken token) =>
        store.DeferAsync(batch, delay, token);
    public Task<int> PurgeAsync(string owner, TimeSpan retention, int count, CancellationToken token) =>
        store.PurgeAsync(owner, retention, count, token);
}
