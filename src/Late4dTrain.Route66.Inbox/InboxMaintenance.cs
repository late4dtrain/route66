using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.Inbox;

/// <summary>Initializes the optional receipt schema and removes expired receipts for this application.</summary>
public sealed class InboxMaintenance : IWorkProbe
{
    private readonly SemaphoreSlim _initialize = new(1, 1);
    private volatile bool _ready;

    private readonly TimeProvider _clock;

    internal InboxMaintenance(IInboxStore store, InboxSettings settings, MessageEnvelopeFactory factory, ILogger logger, TimeProvider clock)
    {
        Store = store;
        Settings = settings;
        Owner = DeliveryIdentity.ConsumerKey(factory.Source);
        Logger = logger;
        _clock = clock;
        Worker = new WorkerProbe("inbox", settings.CleanupInterval);
        _ready = !settings.EnsureCreated;
    }

    internal IInboxStore Store { get; }
    internal string Owner { get; }
    internal InboxSettings Settings { get; }
    internal ILogger Logger { get; }
    internal WorkerProbe Worker { get; }
    string IWorkProbe.Kind => Worker.Kind;

    async Task<WorkSample?> IWorkProbe.ReadAsync(DateTimeOffset now, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Store is IInboxWorkQuery query ? await query.ReadWorkAsync(Owner, Settings.Retention, token) : null;
    }

    internal async Task EnsureReadyAsync(CancellationToken token)
    {
        if (_ready)
        {
            return;
        }

        await _initialize.WaitAsync(token);
        try
        {
            if (!_ready)
            {
                await Store.InitializeAsync(token);
                _ready = true;
            }
        }
        finally
        {
            _initialize.Release();
        }
    }

    /// <summary>Remove one bounded page of completed receipts older than the configured retention period.</summary>
    public async Task<int> PurgeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await EnsureReadyAsync(cancellationToken);
        Worker.Attempt();
        var count = await Store.PurgeAsync(Owner, Settings.Retention, Settings.BatchSize, cancellationToken);
        if (count > 0)
        {
            Worker.Progress(_clock.GetUtcNow(), count);
            InboxLog.Purged(Logger, count);
        }

        return count;
    }
}
