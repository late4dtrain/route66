# Operating Route66

Start with the [mixed demo exercise](../demo/mixed/README.md#operations-exercise) on isolated brokers using synthetic data. For the repair exercise use the [two independent subscribers](../demo/README.md#one-event-two-independent-subscribers), a durable recovery provider and an enlisted inbox. The [incident tests](../src/Late4dTrain.Route66.Operations.Tests/Management/IncidentTests.cs) inject the failure and restart the host between acceptance and delivery.

## Dashboard and alerts

1. Collect the [Route66 meter and traces](../README.md#tracing-and-metrics). Configure the [Operations registrations](../src/Late4dTrain.Route66.Operations.Extensions.Microsoft.DependencyInjection/README.md) and scrape through the host's exporter. Verify the [instrument names and units](../src/Late4dTrain.Route66.Operations/README.md#measurement-contract) against an actual scrape.
2. Import [the example dashboard](operations/dashboard.json) into Grafana, select a Prometheus data source scoped to one service and environment, then load [the example rules](operations/alerts.yml) into a test Prometheus. The examples assume dots become underscores, durations use seconds, counters end in `_total` and histograms expose buckets. Adjust the names and `job` selector to match the exporter. No exporter or monitoring server starts with the library.
3. Confirm that a quiet active receiver reports one. Ten due rows observed by two replicas should yield ten. A future schedule should contribute zero until due. Use the maximum of fresh counts by owner and alias or a designated reporter. Sum active receivers. Take rates before summing counters so process resets are handled correctly.
4. Exercise an empty store, a disconnected probe and a stopped poller. Expect zero due with no oldest age for empty storage, availability zero and no count on failed reads, then stale one after expiry. A never-successful probe has no observation age. Suppress interpolation and zero filling. Watch scrape failures and missing targets separately. Treat an estimated zero as inconclusive.
5. The first panel uses the mixed API's `demo.order.duration` histogram, measured from the board accepting an order until its first transition to served. This includes queueing, both preparations and retries. Replace it with the equivalent business histogram in your host. Handler durations alone omit queueing. The panel is empty before the first observation.

### Configure and clear alerts

Set thresholds from actual service objectives and worker intervals. Edit `expr`, `for` and `keep_firing_for` in the example rules. Apply the policy per service and environment. Route the `team` label to the on-call owner. The two-minute recovery hold suppresses brief changes in signal. Confirm the following recovery thresholds before closing an incident.

| Signal | Example trigger | Owner and action | Close when stable |
| --- | --- | --- | --- |
| Required intake | No active replica for one minute beyond normal reconnect time | Messaging checks subscriptions, network and credentials | At least one replica remains active through two polls |
| Overdue work | Oldest due or originally scheduled item exceeds 300 seconds for two minutes | Service owner checks downstream processing and checkpoints | Both ages fall below 240 seconds or a fresh exact count confirms an empty queue |
| Growth | More than 0.1 new due items per second for five minutes over a ten-minute window | Service owner compares arrival and completion rates | Growth is non-positive for ten minutes |
| Missed sweep | No first sweep for two minutes, or more than 180 seconds since success for two minutes | Service owner checks initialization and worker logs | Two complete sweeps meet the budget |
| Lease losses | More than two in ten minutes | Storage owner checks lock latency, lease duration and competing replicas | No losses for ten minutes |
| Cleanup | Expired for more than one hour | Storage owner checks retention and purge access | Expiry age below 45 minutes or no expired receipts |
| Quarantine | Any quarantined item for one minute | Service owner inspects new records and assigns each a decision | Fresh count returns to zero and expected effects reconcile |
| Missing data | All replicas unavailable or exporter inaccessible for two minutes | Monitoring owner restores access and verifies discovery | Fresh reads and successful scrapes for two minutes |

A missing receiver series cannot prove all consumers are down. Alert on unavailable or stale observations as well as lost subscriptions. Configure a target inventory for exporters that disappear from discovery.

## Repair one failed delivery

Use the authenticated [management facade](../src/Late4dTrain.Route66.Operations.Recovery/README.md) or the [optional HTTP adapter](../src/Late4dTrain.Route66.Operations.AspNetCore/README.md). Keep mutation permissions disabled until the drill works. The example owner is `orders` and the endpoint is `order-board`.

1. Identify the stage. Compare the board and notifications observations, successful worker sweeps, pending ages, handler errors and settlement outcomes. A successful callback followed by a failed completion can cause redelivery. Check the application receipt and business row before another attempt. Never infer a failed business commit from a lost acknowledgement.
2. Stabilise the affected component. Use its lifecycle API if intake must stop. A failed HTTP readiness check alone cannot pause a broker. Leave healthy subscribers running.
3. Repair the underlying dependency. With the inspect grant, page through `GET /route66/orders/order-board/failed` and read the selected `/work/{recordId}`. Keep the opaque ID and revision in the restricted incident record. Do not copy a payload, connection detail or raw exception.
4. Reconcile the original endpoint, source, event ID, previous effects and any in-flight lease. Ensure preview allows resume. Obtain the separate resume grant for this endpoint. Supply the previewed revision, a unique operation ID and a short non-sensitive reason. Reuse the same values after a lost response. On conflict, inspect the current record and audit decision before acting.
5. A 202 response confirms an accepted operation. Poll its status reference until the worker completes or the item returns to quarantine. Correlate the replay activity link with the original send and processing spans in a restricted trace view. Exclude payloads, untrusted headers and exception text from exports. Keep identifiers out of metric labels.
6. Verify the original board effect exactly once and one unchanged notification. Confirm the new revision, actor, operation ID and decision in the owning store's audit. Reconcile accepted repairs before changing retention or rolling back. Escalate ambiguous effects or repeated quarantine to the service owner.

## Incident decisions

Apply the preview, authorisation and reconciliation steps above to every eligible recovery item. Use the feature's own controls for outgoing batches and saga work. The broker recovery bridge cannot change those records.

| Incident | Evidence and stabilisation | Repair, confirmation and escalation |
| --- | --- | --- |
| Consumer loss | All board replicas inactive, liveness healthy. Check local lifecycle cause and native backlog. Keep notifications online. | Restore broker access and wait for one active consumer on each intended replica. Let ordinary redeliveries drain. Resume only independently quarantined work. Escalate repeated cancellation to messaging. |
| Unknown contract | A rejection or dead letter follows a deployment. Hold incompatible writers. | Install an explicit alias or converter and the correct subscription rules. With import permission use only the mapped source and a small limit. Import persists before acknowledgement and never publishes. Preview the imported item separately. Escalate missing provenance to the producer. |
| Expired lease | Lease-loss counter rises, handoff or completion status uncertain. Avoid another manual publisher. | Repair store latency and clock or capacity problems. Let the worker reacquire eligible work. Check receipts and the saved checkpoint. Escalate competing writes beyond the lease budget. |
| Scheduled backlog | Compare original deadline age with eligible retry age. Exclude future schedules. | Restore dispatcher access, check successful sweeps and inspect the [outbox quarantine](../src/Late4dTrain.Route66.Outbox/README.md#quarantine-and-resume). Check the original ID and scheduled effect. Escalate a missed business deadline. |
| Poison message | Repeated validation or handler failures, quarantine increasing while other work advances. Keep the item parked. | Restore a compatible reader or repair the failing dependency before one conditional resume. Never edit a payload or route. Escalate an unreadable or conflicting identity instead of forcing a replay. |

## Rollout and rollback

Measure query duration, database load and scan plans against an unmonitored replica. Provision the documented quarantine indexes. Start with one observer and read-only grants, then validate alerts and shutdown before wiring deployment probes. If necessary unmap HTTP writes first, preserve the accepted operations and audit history, then withdraw checks or polling. Workers and receipts remain independent.
