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
    private readonly Route66Metrics _metrics;

    internal InboxMaintenance(IInboxStore store, InboxSettings settings, MessageEnvelopeFactory factory, ILogger logger, TimeProvider clock, Route66Metrics metrics)
    {
        Store = store;
        Settings = settings;
        Owner = DeliveryIdentity.ConsumerKey(factory.Source);
        Logger = logger;
        _clock = clock;
        _metrics = metrics;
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
    public Task<int> PurgeAsync(CancellationToken cancellationToken = default) =>
        PurgePageAsync(Settings.BatchSize, cancellationToken);

    internal async Task<int> PurgePageAsync(int pageSize, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await EnsureReadyAsync(cancellationToken);
        Worker.Attempt();
        var start = _clock.GetTimestamp();
        int count;
        try
        {
            count = await Store.PurgeAsync(Owner, Settings.Retention, pageSize, cancellationToken);
        }
        finally
        {
            _metrics.RecordPurgeDuration(Worker.Kind, _clock.GetElapsedTime(start));
        }
        if (count > 0)
        {
            Worker.Progress(_clock.GetUtcNow(), count);
            InboxLog.Purged(Logger, count);
        }

        return count;
    }
}
