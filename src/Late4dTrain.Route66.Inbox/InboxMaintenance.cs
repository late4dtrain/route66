using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.Inbox;

/// <summary>Initializes the optional receipt schema and removes expired receipts for this application.</summary>
public sealed class InboxMaintenance
{
    private readonly SemaphoreSlim _initialize = new(1, 1);
    private volatile bool _ready;

    internal InboxMaintenance(IInboxStore store, InboxSettings settings, MessageEnvelopeFactory factory, ILogger logger)
    {
        Store = store;
        Settings = settings;
        Owner = MessageMetadata.ReceiptOwner(factory.Source);
        Logger = logger;
        _ready = !settings.EnsureCreated;
    }

    internal IInboxStore Store { get; }
    internal string Owner { get; }
    internal InboxSettings Settings { get; }
    internal ILogger Logger { get; }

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
        var count = await Store.PurgeAsync(Owner, Settings.Retention, Settings.BatchSize, cancellationToken);
        if (count > 0)
        {
            InboxLog.Purged(Logger, count);
        }

        return count;
    }
}

internal sealed class InboxCleanupService : BackgroundService
{
    private readonly InboxMaintenance _inbox;
    private readonly TimeProvider _clock;

    public InboxCleanupService(InboxMaintenance inbox, TimeProvider clock)
    {
        _inbox = inbox;
        _clock = clock;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _inbox.PurgeAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                InboxLog.PurgeFailed(_inbox.Logger, exception);
            }

            await _clock.Delay(_inbox.Settings.CleanupInterval, stoppingToken);
        }
    }
}
