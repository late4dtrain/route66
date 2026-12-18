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
| Persistent receive failure | A required active replica reports a receive fault for one minute | Messaging checks connection and receive failures, then confirms the correct subscription | A delivery or verified receive probe clears the fault and two fresh polls confirm recovery |
| Overdue work | Oldest due or originally scheduled item exceeds 300 seconds for two minutes | Service owner checks downstream processing and checkpoints | Both ages fall below 240 seconds or a fresh exact count confirms an empty queue |
| Growth | More than 0.1 new due items per second for five minutes over a ten-minute window | Service owner compares arrival and completion rates | Growth is non-positive for ten minutes |
| Missed sweep | No first sweep for two minutes, or more than 180 seconds since success for two minutes | Service owner checks initialization and worker logs | Two complete sweeps meet the budget |
| Lease losses | More than two in ten minutes | Storage owner checks lock latency, lease duration and competing replicas | No losses for ten minutes |
| Cleanup | Expired for more than one hour | Storage owner checks retention and purge access | Expiry age below 45 minutes or no expired receipts |
| Quarantine | Any quarantined item for one minute | Service owner inspects new records and assigns each a decision | Fresh count returns to zero and expected effects reconcile |
| Missing data | All replicas unavailable or exporter inaccessible for two minutes | Monitoring owner restores access and verifies discovery | Fresh reads and successful scrapes for two minutes |

A missing receiver series cannot prove all consumers are down. Alert on unavailable or stale observations as well as lost subscriptions. Configure a target inventory for exporters that disappear from discovery.

### Distinguish idle intake from a failed receive path

An active Service Bus processor can repeatedly fail to receive. Route66 records consecutive receive and connection errors separately from handler failures, failed acknowledgements and expected cancellation. Inspect `route66.receiver.consecutive_errors` and `route66.receiver.receive_fault` by configured owner and component alias. Readiness reads cached observations. Liveness is independent of broker health.

With the defaults, the third consecutive error and 30 seconds since the first are both required. Grace starts at the later of the first poll that sees three errors and the end of the 30-second duration. A required receiver degrades during the 30-second recovery grace and becomes unhealthy if the interruption persists. Changing error types cannot restart that grace. An optional receiver degrades. The application should verify processor ownership before restarting it.

For a conservative readiness bound, start at the later of the third error or the end of the 30-second duration. Add the grace, a maximum jittered poll interval (11 seconds by default), and one probe timeout (3 seconds). This gives 44 seconds after that later point while the poller runs normally. With the third error in the first 30 seconds, allow up to 74 seconds from the first error. A stopped poller must also trigger stale-observation handling.

The fault gauge is available during grace. The [sample receive failure rule](operations/alerts.yml) evaluates every 10 seconds. Other rules still evaluate every 30 seconds. With 11 seconds for polling, 3 seconds for the probe, 15 seconds for scraping, 10 seconds for evaluation and a one-minute hold, the nominal allowance is 99 seconds after the persistence threshold. When the third error occurs within 30 seconds, this leaves 20 seconds of the 149-second alert target for scheduling and notification delays. The one-minute firing hold and two-minute recovery hold are unchanged.

In the [local exercise](../build/LocalMonitor/README.md), compare the first fault scrape, the rule’s logical activation time, the observed pending and firing states and the notification arrival. A late evaluation can exhaust the budget even when readiness changes on time. Check rule scheduling and scrape freshness before changing receiver settings. If adopting the revised example on an existing monitoring server, check for a new pending period when moving the alert between groups.

| Exercise | Expected evidence |
|---|---|
| Leave an active queue empty | No receive fault. Absence of messages alone never counts as an error. |
| Disconnect the exporter or remove its target | The scrape alert fires when the target is down or the entire job disappears. Check discovery separately for one missing replica. A missing gauge is not a healthy zero. |
| Inject persistent receive errors while active | The lifecycle gauge can stay at one while the fault gauge rises. A successful depth check or a restart alone leaves the interruption unresolved. |
| Restore intake | One successful delivery clears the fault. For a quiet queue, capture `loop.ReceivePath`, independently verify a successful receive on the intended entity and call `loop.ConfirmReceivePath(observed)`. A stale snapshot cannot erase newer failures. Keep this I/O outside the health endpoint. |

## Operator capabilities

| Feature | Inspect | Permitted repair |
|---|---|---|
| Inbox | Receipt counts, expiry and cleanup progress | Purge expired receipts within the retention policy. A receipt has no replay action. |
| Incoming recovery | [Scoped quarantine pages and metadata preview](../src/Late4dTrain.Route66.Recovery/README.md#recovery-runbook) using the configured owner and endpoint | Authorised conditional resume or bounded import from the mapped dead-letter source. Only this adapter exposes HTTP writes. |
| Outbox | [Failure list and preview](../src/Late4dTrain.Route66.Outbox/README.md#quarantine-and-resume) by opaque batch ID | Trusted in-process resume with the inspected revision, a unique operation GUID and a single-line reason of at most 256 characters. Reconcile uncertain delivery first. |
| Saga sends | [Pending sends](../src/Late4dTrain.Route66.Sagas/README.md#quarantine-and-resume) by registered name and authorised key | Trusted in-process resume of the quarantined head with the same revision, operation ID and reason. |
| Saga timers | [Timer pages](../src/Late4dTrain.Route66.Sagas/README.md#recover-a-failed-deadline) and the per-key deadline audit | Trusted in-process resume after verifying key, instance, name, generation, revision and actor. Repair mappings before resuming. |

Authenticate the operator first. Resolve the owner, endpoint and feature from the host's allowlist. Use metadata-only previews, copy the returned identifier and revision exactly and keep saga business keys inside the trusted application. Continue with the returned opaque cursor even when a page contains no visible results. Stop on a null cursor. Restart inspection if the cursor is rejected. A cursor grants no access.

For incoming recovery, share a protected 32-byte cursor key across replicas when pagination must survive restarts. Configure it with `UseCursorSigningKey` on the recovery policy. Default cursors are local to a process. For saga inspection, continue on the same registration. Saga operation IDs, reasons and timer operator IDs must be printable and at most 128 characters. Authorise in-process repair separately and record the actor in the host's incident log. No additional remote writers are installed. For a lost response, repeat only the identical scoped decision. A stale or changed decision requires fresh inspection. Acceptance means the repair is durable. Confirm the actual business effect separately.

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
