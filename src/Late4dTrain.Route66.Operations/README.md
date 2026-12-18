# Route66 Operations

Use the [DI package](../Late4dTrain.Route66.Operations.Extensions.Microsoft.DependencyInjection/README.md) for polling and health checks. [Recovery management](../Late4dTrain.Route66.Operations.Recovery/README.md) and [HTTP routing](../Late4dTrain.Route66.Operations.AspNetCore/README.md) are separate opt-ins.

## Measurement contract

The [existing meter, traces](../../README.md#tracing-and-metrics) and [log events](../../README.md#log-events) remain in place. Use `route66.handler.duration` for callback failures, `route66.settlements` for local settlement results and `route66.saga.conflicts` for state conflicts. The operations gauges read immutable samples. No scrape calls an SDK, a store or a user probe.

All names below start with `route66.`. Dimensions are configured owner, component alias, role and required flag. Use one alias for one component on each replica. The exporter provides the instance identifier. Observer, receiver and worker series are local. For a shared store or native queue, select one reporter or take the maximum across fresh replicas per owner and alias. Never sum replicated backlog. Worker attempts, lost leases and purge totals are observable counters that reset on worker restart. Instantaneous gauges reflect the current sample. Missing fields have no series. Stale or failed samples suppress values while keeping availability and age visible.

| Instrument | Unit | Interpretation |
| --- | --- | --- |
| `observation.available` | `1` | One if the current reading is usable. Minimum across replicas detects a missing reporter. |
| `observation.stale` | `1` | One after expiry. Use maximum to detect an expired sample. |
| `observation.age` | `s` | Time since the last successful observation. Use maximum. |
| `receiver.active` | `1` | One for an active local subscription. Sum across replicas. |
| `receiver.receive_fault` | `1` | One for a persistent receive interruption on an active processor, including grace. Use maximum by alias. |
| `receiver.consecutive_errors` | `{error}` | Receive errors since the last successful intake or independently verified recovery. Use maximum by alias. |
| `receiver.callbacks` | `{callback}` | Active callbacks. Sum across replicas. |
| `worker.last_success_age` | `s` | Seconds since a completed sweep, including empty sweeps. Use maximum by role. |
| `worker.last_progress_age` | `s` | Seconds since useful work. Compare with eligible work before alerting. |
| `worker.attempts` | `{attempt}` | Worker attempts since startup. Sum rates per replica. |
| `worker.lease_losses` | `{lease}` | Lease losses since startup. Sum rates per replica. |
| `receipts.purged` | `{receipt}` | Completed purges since startup, in receipts. Sum rates per replica. |
| `work.due` | `{item}` | Eligible items. Future schedules are excluded. |
| `work.oldest_due_age` | `s` | Age of the oldest eligible item. |
| `work.quarantined` | `{item}` | Items awaiting intervention. |
| `work.leased` | `{item}` | Items under lease. |
| `work.eligible_retries` | `{item}` | Retries eligible now. |
| `work.oldest_retry_age` | `s` | Age from the oldest eligible retry time. |
| `work.oldest_overdue_schedule_age` | `s` | Age from the original scheduled due time. |
| `receipts.expired` | `{receipt}` | Receipts awaiting cleanup. |
| `receipts.oldest_expired_age` | `s` | Seconds since the oldest eligible receipt expired. |
| `work.estimated` | `1` | One for a bounded estimate. |
| `broker.backlog` | `{message}` | Native queue or subscription backlog from a host monitor. |
| `broker.dead_letters` | `{message}` | Native dead-letter depth from a host monitor. |

Keep aliases stable and independent of payloads, connection details and user identities. Set the sampling interval against measured query cost. The two receive-path gauges are emitted only for an available [receive-path probe](../Late4dTrain.Route66.Core/Receiving/IReceiverProbe.cs). Continue monitoring the availability, stale, lifecycle and exporter signals separately.
