using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.Diagnostics;
using RabbitMQ.Client;

namespace Late4dTrain.Route66.RabbitMq;

// A slot stays charged through channel creation, confirmation and any retirement. An SDK
// operation which ignores cancellation cannot cause an extra channel to be created.
internal sealed class RabbitMqPublisherPool : IAsyncDisposable
{
    private readonly RabbitMqPublisherPoolOptions _settings;
    private readonly Func<CancellationToken, Task<IConnection>> _connect;
    private readonly CreateChannelOptions _options;
    private readonly TimeProvider _clock;
    private readonly RabbitMqPublisherMetrics _metrics;
    private readonly SemaphoreSlim _slots;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource<bool> _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _sync = new();
    private readonly Queue<Entry> _idle = new();
    private readonly HashSet<Entry> _rented = new();
    private int _active;
    private long _generation;
    private bool _stopping;

    private sealed class Entry
    {
        public Entry(IConnection connection, IChannel channel, long generation)
        {
            Connection = connection;
            Channel = channel;
            Generation = generation;
        }

        public IConnection Connection { get; }
        public IChannel Channel { get; }
        public long Generation { get; }
        public long ReturnedAt { get; set; }
    }

    public RabbitMqPublisherPool(RabbitMqPublisherPoolOptions settings, Func<CancellationToken, Task<IConnection>> connect,
        CreateChannelOptions options, TimeProvider clock, Route66Metrics metrics)
    {
        _settings = settings;
        _connect = connect;
        _options = options;
        _clock = clock;
        _metrics = RabbitMqPublisherMetrics.For(metrics);
        _slots = new SemaphoreSlim(settings.Size, settings.Size);
    }

    public void Invalidate()
    {
        lock (_sync) _generation++;
    }

    public void CheckGeneration(long generation)
    {
        lock (_sync)
        {
            if (generation != _generation) throw new IOException("The RabbitMQ publisher connection was interrupted.");
        }
    }

    // Keep the publisher delegate and its captured message off the unpooled path.
    public Task PublishAsync(string exchange, string key, bool mandatory, BasicProperties properties, ReadOnlyMemory<byte> body,
        CancellationToken token) => PublishAsync((channel, _, _) =>
            channel.BasicPublishAsync(exchange, key, mandatory, properties, body, token).AsTask(), token);

    public async Task PublishAsync(Func<IChannel, IConnection, long, Task> publish, CancellationToken token)
    {
        var entry = await RentAsync(token);
        var confirmed = false;
        try
        {
            token.ThrowIfCancellationRequested();
            CheckGeneration(entry.Generation);
            await publish(entry.Channel, entry.Connection, entry.Generation);
            confirmed = !token.IsCancellationRequested;
        }
        finally
        {
            await ReturnAsync(entry, confirmed);
        }
    }

    private async Task<Entry> RentAsync(CancellationToken token)
    {
        var start = _clock.GetTimestamp();
        using var timeout = _clock.CreateCancellationTokenSource(_settings.RentalTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token, _shutdown.Token);
        try
        {
            await _slots.WaitAsync(linked.Token);
            lock (_sync)
            {
                if (_stopping)
                {
                    _slots.Release();
                    throw new ObjectDisposedException(nameof(RabbitMqConnection));
                }
                _active++;
            }
            var opening = OpenAsync(linked.Token);
            try
            {
                var entry = await opening.WaitAsync(Timeout.InfiniteTimeSpan, _clock, linked.Token);
                lock (_sync)
                {
                    linked.Token.ThrowIfCancellationRequested();
                    if (_stopping) throw new ObjectDisposedException(nameof(RabbitMqConnection));
                    if (entry.Generation != _generation || !entry.Connection.IsOpen || !entry.Channel.IsOpen)
                        throw new IOException("The RabbitMQ publisher disconnected during rental.");
                    _rented.Add(entry);
                }
                _metrics.Rented();
                _metrics.ChangeInUse(1);
                return entry;
            }
            catch
            {
                _ = RetireOpeningAsync(opening);
                throw;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && _shutdown.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(RabbitMqConnection));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new BrokerOverloadedException("channel-timeout");
        }
        finally
        {
            _metrics.RecordRental(_clock.GetElapsedTime(start).TotalSeconds);
        }
    }

    private async Task<Entry> OpenAsync(CancellationToken token)
    {
        var connection = await _connect(token);
        Entry? previous;
        long generation;
        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            generation = _generation;
            previous = _idle.Count == 0 ? null : _idle.Dequeue();
        }
        if (previous is not null)
        {
            if (previous.Connection == connection && previous.Generation == generation && previous.Channel.IsOpen &&
                _clock.GetElapsedTime(previous.ReturnedAt) < _settings.IdleTimeout)
                return previous;
            await DiscardAsync(previous);
        }

        token.ThrowIfCancellationRequested();
        var channel = await connection.CreateChannelAsync(_options, token);
        _metrics.Created();
        return new Entry(connection, channel, generation);
    }

    private async Task RetireOpeningAsync(Task<Entry> opening)
    {
        try
        {
            await DiscardAsync(await opening);
        }
        catch
        {
            // The caller already observed the failed or cancelled rental.
        }
        finally
        {
            ReleaseSlot();
        }
    }

    private async Task ReturnAsync(Entry entry, bool confirmed)
    {
        try
        {
            bool reuse;
            lock (_sync)
            {
                if (!_rented.Remove(entry)) return; // Forced retirement already owns this channel.
                reuse = confirmed && !_stopping && entry.Generation == _generation &&
                    entry.Connection.IsOpen && entry.Channel.IsOpen;
                if (reuse)
                {
                    entry.ReturnedAt = _clock.GetTimestamp();
                    _idle.Enqueue(entry);
                }
            }
            _metrics.ChangeInUse(-1);
            if (!reuse) await DiscardAsync(entry);
        }
        catch when (!confirmed)
        {
            // Keep the original publish failure, including a mandatory return.
        }
        finally
        {
            ReleaseSlot();
        }
    }

    private void ReleaseSlot()
    {
        lock (_sync)
        {
            if (--_active == 0 && _stopping) _drained.TrySetResult(true);
        }
        _slots.Release();
    }

    private async Task DiscardAsync(Entry entry)
    {
        _metrics.Discarded();
        await entry.Channel.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            _stopping = true;
            if (_active == 0) _drained.TrySetResult(true);
        }
        _shutdown.Cancel();
        try
        {
            await _drained.Task.WaitAsync(_settings.ShutdownTimeout, _clock, CancellationToken.None);
        }
        catch (TimeoutException)
        {
            // A broker confirmation may never arrive. A late return no longer owns the channel.
        }

        Entry[] remaining;
        int forced;
        lock (_sync)
        {
            forced = _rented.Count;
            _generation++;
            remaining = _idle.Concat(_rented).ToArray();
            _idle.Clear();
            _rented.Clear();
        }
        if (forced > 0) _metrics.ChangeInUse(-forced);
        await Task.WhenAll(remaining.Select(DiscardAsync));
    }
}
