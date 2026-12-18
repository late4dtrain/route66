using System.Diagnostics.Metrics;
using Late4dTrain.Route66.Receiving;

namespace Late4dTrain.Route66.Operations;

internal static class OperationsMetrics
{
    internal static void Register(Meter meter, TimeProvider clock, OperationsMonitor monitor)
    {
        double? Age(DateTimeOffset? start) => start is { } time ? Math.Max(0, (clock.GetUtcNow() - time).TotalSeconds) : null;

        IEnumerable<Measurement<double>> Collect(Func<Observation, double?> value)
        {
            if (monitor.Stopping) yield break;
            foreach (var observation in monitor.Read())
            {
                if (value(observation) is { } number)
                    yield return new Measurement<double>(number,
                        new KeyValuePair<string, object?>("route66.owner", observation.Owner),
                        new KeyValuePair<string, object?>("route66.component", observation.Alias),
                        new KeyValuePair<string, object?>("route66.role", observation.Kind.ToString()),
                        new KeyValuePair<string, object?>("route66.required", observation.Required));
            }
        }

        void Gauge(string name, string unit, Func<Observation, double?> value) =>
            meter.CreateObservableGauge<double>(name, () => Collect(value), unit);

        void Total(string name, string unit, Func<Observation, double?> value) =>
            meter.CreateObservableCounter<double>(name, () => Collect(value), unit);

        Gauge("route66.observation.available", "1", s => s.Availability == Availability.Available ? 1 : 0);
        Gauge("route66.observation.stale", "1", s => s.Availability == Availability.Stale ? 1 : 0);
        Gauge("route66.observation.age", "s", s => Age(s.ObservedAt));
        Gauge("route66.receiver.active", "1", s => s.State == null ? null : s.State == ReceiverState.Active ? 1 : 0);
        Gauge("route66.receiver.receive_fault", "1", s => s.ReceivePath is null ? null : s.Reason == "receive_failed" ? 1 : 0);
        Gauge("route66.receiver.consecutive_errors", "{error}", s => s.ReceivePath?.ConsecutiveErrors);
        Gauge("route66.receiver.callbacks", "{callback}", s => s.ActiveCallbacks);
        Gauge("route66.worker.last_success_age", "s", s => Age(s.Worker?.LastSuccess));
        Gauge("route66.worker.last_progress_age", "s", s => Age(s.Worker?.LastProgress));
        Total("route66.worker.attempts", "{attempt}", s => s.Worker?.Attempts);
        Total("route66.worker.lease_losses", "{lease}", s => s.Worker?.LeaseLosses);
        Total("route66.receipts.purged", "{receipt}", s => s.Worker?.Purged);
        Gauge("route66.work.due", "{item}", s => s.Work?.Due);
        Gauge("route66.work.oldest_due_age", "s", s => Age(s.Work?.OldestDue));
        Gauge("route66.work.quarantined", "{item}", s => s.Work?.Quarantined);
        Gauge("route66.work.leased", "{item}", s => s.Work?.Leased);
        Gauge("route66.work.eligible_retries", "{item}", s => s.Work?.EligibleRetries);
        Gauge("route66.work.oldest_retry_age", "s", s => Age(s.Work?.OldestEligibleRetry));
        Gauge("route66.work.oldest_overdue_schedule_age", "s", s => Age(s.Work?.OldestOverdueSchedule));
        Gauge("route66.receipts.expired", "{receipt}", s => s.Work?.Expired);
        Gauge("route66.receipts.oldest_expired_age", "s", s => Age(s.Work?.OldestExpired));
        Gauge("route66.work.estimated", "1", s => s.Work == null ? null : s.Work.Estimated ? 1 : 0);
        Gauge("route66.broker.backlog", "{message}", s => s.Broker?.Backlog);
        Gauge("route66.broker.dead_letters", "{message}", s => s.Broker?.DeadLetters);
    }
}
