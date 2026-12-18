using System.Text.Json;
using System.Text.Json.Serialization;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Outbox;

// One coordinator per batch. Only the publisher runs concurrently. Start, renewal and
// checkpoint are serial store operations, so a heartbeat cannot race the next cursor.
internal sealed class OutboxDeliveryLease
{
    private readonly OutboxDispatcher _dispatcher;
    private readonly OutboxBatch _batch;
    private readonly IOutboxLeaseStore _store;
    private readonly TimeSpan _interval;
    private readonly string? _digest;

    public OutboxDeliveryLease(OutboxDispatcher dispatcher, OutboxBatch batch, IOutboxLeaseStore store)
    {
        _dispatcher = dispatcher;
        _batch = batch;
        _store = store;
        var duration = dispatcher.Settings.LeaseDuration;
        _interval = TimeSpan.FromMilliseconds(Math.Min(int.MaxValue, Math.Max(1, Math.Floor(duration.TotalMilliseconds / 3))));
        if (dispatcher.Settings.MaxDeliveryAttempts.HasValue)
            _digest = DeliveryIdentity.ConsumerKey(batch.Payload);
    }

    // The marker is distinct from the failure history and is cleared atomically with
    // progress. If the process dies after confirmation, the outcome is still unknown.
    private sealed class Attempt
    {
        [JsonRequired] public string ReceiptId { get; set; } = null!;
        [JsonRequired] public int Cursor { get; set; }
        [JsonRequired] public string MessageId { get; set; } = null!;
        [JsonRequired] public string PayloadDigest { get; set; } = null!;
        [JsonRequired] public DateTimeOffset? DueAt { get; set; }
        [JsonRequired] public DateTimeOffset StartedAt { get; set; }
    }

    public OutboxFailure Abandoned(string data, OutboxFailure? previous)
    {
        Attempt? attempt;
        try
        {
            attempt = JsonSerializer.Deserialize<Attempt>(data);
        }
        catch (ArgumentException error)
        {
            throw new JsonException("Invalid outbox attempt encoding.", error);
        }
        if (attempt is null || attempt.ReceiptId != _batch.Id || attempt.Cursor != _batch.NextIndex ||
            attempt.PayloadDigest != _digest || attempt.DueAt != _batch.DueAt ||
            !MessageMetadata.IsValidIdentifier(attempt.MessageId) ||
            previous is not null && (previous.Quarantined || previous.PayloadDigest != _digest ||
                previous.DueAt != _batch.DueAt || previous.NextIndex > attempt.Cursor))
            throw new JsonException("Invalid outbox attempt marker.");

        return OutboxFailure.Record(_batch, attempt.Cursor, attempt.MessageId, "delivery_unknown", previous,
            _dispatcher.Clock.GetUtcNow(), _dispatcher.Settings, attempt.StartedAt);
    }

    public enum Outcome { Confirmed, Lost, TimedOut }

    public DateTimeOffset AttemptStartedAt { get; private set; }

    public async Task<Outcome> SendAsync(int cursor, string id,
        Func<CancellationToken, CancellationToken, Task> publish, CancellationToken token)
    {
        var clock = _dispatcher.Clock;
        var duration = _dispatcher.Settings.LeaseDuration;
        var timeout = _dispatcher.Settings.DeliveryTimeout!.Value;
        var lastRenewal = clock.GetTimestamp();
        AttemptStartedAt = clock.GetUtcNow();
        var attempt = _digest is null ? null : JsonSerializer.Serialize(new Attempt
        {
            ReceiptId = _batch.Id,
            Cursor = cursor,
            MessageId = id,
            PayloadDigest = _digest,
            DueAt = _batch.DueAt,
            StartedAt = AttemptStartedAt
        });
        using var deadline = clock.CreateCancellationTokenSource(timeout);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        var stop = wait.Token;
        if (!await RenewAsync(attempt)) return Outcome.Lost;

        // Keep caller cancellation and the deadline independent of synchronous Direct
        // handlers and of any cancellation callbacks registered by the publisher.
        var execution = new CancellationTokenSource();
        var pulse = NextPulse();
        var send = Task.Run(() =>
        {
            stop.ThrowIfCancellationRequested();
            // The admission token closes immediately, even while SDK cancellation is still
            // queued. Recheck it after synchronous conversion before invoking the transport.
            return publish(stop, execution.Token);
        }, execution.Token);
        try
        {
            while (await Task.WhenAny(send, pulse) != send && !stop.IsCancellationRequested)
            {
                if (!await RenewAsync(null)) return Outcome.Lost;
                pulse = NextPulse();
            }
            token.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested) return Outcome.TimedOut;
            await send;
            return Outcome.Confirmed;
        }
        finally
        {
            wait.Cancel();
            if (send.IsCompleted)
            {
                _ = send.Exception;
                execution.Dispose();
            }
            else _ = CancelAndDrainAsync(send, execution);
        }

        Task NextPulse()
        {
            // Include the time spent waiting for the store in the renewal interval.
            var delay = _interval - clock.GetElapsedTime(lastRenewal);
            return clock.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, stop);
        }

        async Task<bool> RenewAsync(string? marker)
        {
            Task<bool>? renewal = null;
            try
            {
                // A missing response must not keep publication running after the last
                // acknowledged lease expires, even when the send budget is much longer.
                var remaining = duration - clock.GetElapsedTime(lastRenewal);
                if (remaining <= TimeSpan.Zero) return false;
                using var expiry = clock.CreateCancellationTokenSource(remaining < timeout ? remaining : timeout);
                using var request = CancellationTokenSource.CreateLinkedTokenSource(stop, expiry.Token);
                var started = clock.GetTimestamp();
                renewal = _store.TryRenewAsync(_batch, cursor, duration, marker, request.Token);
                var acknowledged = await renewal.WaitAsync(Timeout.InfiniteTimeSpan, clock, request.Token);
                token.ThrowIfCancellationRequested();
                // A successful response can arrive after the store's lease has already
                // expired. Do not begin publication on such an acknowledgement.
                if (!acknowledged || request.IsCancellationRequested || clock.GetElapsedTime(lastRenewal) >= duration)
                    return false;
                lastRenewal = started;
                return true;
            }
            catch (Exception)
            {
                // No acknowledgement means ownership is uncertain. Never release the
                // lease or write a failure here. The next claimant reconciles the marker.
                if (renewal is not null)
                    _ = renewal.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                token.ThrowIfCancellationRequested();
                return false;
            }
        }
    }

    private static async Task CancelAndDrainAsync(Task send, CancellationTokenSource execution)
    {
        try
        {
            await Task.WhenAll(send, Task.Run(execution.Cancel)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Observe the late result without writing through an expired lease.
        }
        finally
        {
            execution.Dispose();
        }
    }
}
