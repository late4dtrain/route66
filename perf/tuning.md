# Sizing a Route66 deployment

Start with the [load driver](README.md) and [local measurements](results/README.md). Define a latency target from scheduled arrival to the last required business effect. Report broker confirmation, settlement, duplicate attempts and rejected work separately. If a run misses its effects or saturates the driver, reduce the offered rate before using it for sizing. A new replica can move the bottleneck to a shared database, a hot session or a broker connection.

## Allocate a process budget

1. Measure the p99 handler and confirmation times, actual encoded size and handler allocations with the real payload distribution. Choose the maximum concurrent handler count the downstream store can sustain. Allow connections for recovery, claims, health checks and maintenance.
2. For each active publisher destination, estimate initial concurrency from target operations per second times mean confirmation time in seconds. Leave headroom for the observed tail. Divide the process memory and broker budgets across destinations before setting `MaxInFlight`. Treat `QueueLimit` as a bound on waiting callers. Their message objects still occupy memory.
3. Bound publisher buffering with the number of in-flight operations times the largest encoded call. Add headroom for the original objects, serializer scratch space, SDK copies and frames. Eight simultaneous calls of up to 256 KiB can hold 2 MiB of encoded data for one destination. Four such destinations permit 8 MiB before this overhead. The serializer can allocate an oversized single item before the encoded limit rejects it. Enforce an application input limit too.
4. Multiply registration budgets by replica count. Four replicas, each configured for 200 messages/s with a burst of 50 on one destination, allow 800 messages/s and a combined burst of 200. These limits are local. Configure a separate coordinated quota if all clients must share a hard ceiling. A batch consumes its item count at admission even if later validation fails.
5. Monitor `route66.admission.queued`, `route66.admission.available`, `route66.admission.wait.duration` and `route66.admission.rejected`. A full queue and falling throughput are reasons to shed load at the producer or schedule durable recovery. Increasing the timeout just holds more callers. A free concurrency permit can still be waiting for tokens.

## Budget connections and delivery locks

| Resource | Start with | Check under pressure |
|---|---|---|
| RabbitMQ | One lazy publishing connection per active client plus a separate receiving connection where needed. A pooled registration has its own cache identity. Size the pool across all destinations using it. | Allow channels for consumers, queries, provisioning and replies outside the pool. Compare channel creation and discard rates to rentals. Idle expiry runs on checkout. Include channel creation in the rental deadline. |
| Service Bus | One sender per configured route, a processor per receiving entity and additional reply links for queries. Session receivers allow one callback per active session. | Measure link count, throttling and time left on each lock at callback entry. A hot session limits effective concurrency. Lock renewal during a callback cannot recover time already spent in prefetch. |
| Database | Include one transaction per active participating handler, plus dispatch, probing, cleanup and recovery connections. | Check pool waits, lease loss, lock waits and transaction duration. An Outbox cleanup page can overlap a later dispatch sweep. |
| Receiver memory | Estimate buffered payloads from prefetch and maximum encoded size. Add active handler state, decoded objects, serializer buffers and pending replies. | RabbitMQ prefetch includes unacknowledged deliveries. Service Bus can hold prefetched messages in addition to active calls. Multiply by active processors and session buffers. |

For example, with four concurrent handlers and eight prefetched Service Bus deliveries, a message at the back can wait roughly two handler waves before its callback. Reserve the wait plus processing, retry and settlement time against the effective lock duration. Measure this with slow handlers and the actual renewal policy. For Outbox and saga leases, include SDK retries, admission, pool rental, acknowledgement and checkpoint writes in the worst-case time between renewals. Bound the caller deadline so a stalled publish cannot occupy the entire lease. On expiry, a different replica can reclaim the work. Receivers still need idempotency.

## Choose the failure boundary

- Keep `Capacity` absent until the initial measurement. Start with a short admission wait and a bounded queue. The circuit counts transient outcomes after SDK retries across a rolling window. Set the cooldown to allow dependency recovery. A neutral probe permits the next probe immediately. Observe transitions before tuning the failure threshold.
- On overload escaping a callback, receivers pause intake and drain. They attempt to resume after at least five seconds, allowing a longer remaining circuit cooldown reported by `RetryAfter`. A later pause or stop wins. Repeated redeliveries can exhaust broker delivery limits, so arrange durable retries for sustained faults. Queries release admission after publishing the request, before waiting for the answer. Bound outstanding query callers separately.
- Enable [publisher pooling](../src/Late4dTrain.Route66.RabbitMq/README.md) one registration at a time. Retire uncertain channels. The pool shutdown budget bounds waiting for borrowers. Final channel and connection disposal can take additional SDK time. Keep the host shutdown deadline longer than this combined budget.
- Choose [batch limits](../README.md#immediate-batches) below the lowest broker and application limits. Preserve IDs, source, stream keys and sequence on replay. Send ordered streams sequentially across calls. RabbitMQ confirms items individually. Service Bus can split one call into several requests. A confirmation says nothing about whether every intended subscriber processed a copy.

## Keep receipt cleanup ahead of arrivals

Approximate the maximum removals per second as `PageSize × MaxPages / intervalSeconds`. Execution time, stagger, short pages, timeouts and competing workers reduce that ceiling. A full Outbox dispatch sweep allows just one page. At 50 expired receipts/s and a 10-second poll interval, even one page should exceed 500 if every dispatch sweep is full. Before increasing page size, check delete latency and contention with due claims. Compare expired counts and oldest age by owner. Sum removal rates across workers sharing that owner.

[Worker settings](../README.md#receipt-cleanup) keep the manual API unchanged. Use a timeout shorter than the maintenance headroom. Providers must honour cancellation. The time budget stops new pages and cancels a pending page cooperatively. A first page that cannot complete backs off. Backoff applies to cleanup alone. Preserve retention long enough for duplicate and replay windows. No new indexes or schema upgrades are required.

## Roll out and revert

Change one setting on one replica. Compare paired runs at the same input rate. Stop on a missing acknowledged effect, violated order, unreconciled ambiguity, lost checkpoint or settlement error. Inspect CPU per distinct effect and median p99 alongside the slowest run and queue occupancy. Check counts after shutdown. A single throughput peak cannot establish a sustainable operating range.

To revert, stop new traffic, await active operations and retain pending identities. Drain and stop the host. Remove `Capacity`, explicit prefetch and `Cleanup`, set `PublisherPool.Size` to zero and revert the caller to individual sends. Restart and verify settlement, backlog age and the number of consumers. No durable replay or migration is part of disabling tuning.
