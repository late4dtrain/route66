# Phase 6 of 6 — Performance and capacity

**Opt-in implementation · Latency and consumer heap targets remain open · 17 December 2026 · Refreshed baseline `main` at `931bbdd`**

[Previous · Operations](production-readiness-05-operations.md)

## Objectives

Increase the number of business events that consumers can process within an agreed latency budget. Bound memory, broker channels and database maintenance work during bursts and outages. Give operators a repeatable way to size a deployment and detect when adding replicas moves the bottleneck to the broker or store.

Success means more **distinct committed effects** on the same hardware. Count retries, duplicates, returns and rejected work separately. Keep at-least-once delivery, explicit settlement and existing public APIs. All tuning is opt-in at first. This phase does not promise exactly-once delivery, global ordering or atomic multi-message publication.

## Dependencies and current constraints

| Input | Constraint on this phase |
| --- | --- |
| [Correctness](production-readiness-01-correctness.md) | Use receiver lifecycle and settlement signals. Preserve required-route checks and mandatory returns during pooling and batching. |
| [Reliable publishing](production-readiness-02-reliable-publishing.md) and [recoverability](production-readiness-03-recoverability.md) | Keep durable schedules, deferred retries, quarantine, lease fencing, recovery identities and per-message progress intact. |
| [Event architecture](production-readiness-04-event-architecture.md) | Respect subscriber isolation, ordering keys and delivery identity. Benchmark ordered and unordered endpoints independently. |
| [Operations](production-readiness-05-operations.md) | Reuse the metric conventions, readiness transitions and backlog views. Start baseline measurements earlier if the necessary counters exist. Refresh the baseline against the actual implementation branch before comparing results. |
| [RabbitMQ connection](../src/Late4dTrain.Route66.RabbitMq/RabbitMqConnection.cs) and [cache](../src/Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection/RabbitMqConnectionCache.cs) | Every ordinary publish opens a confirmed channel. Receivers have separate connections and queries have dedicated channels. Keep that separation. |
| [RabbitMQ receive loop](../src/Late4dTrain.Route66.RabbitMq/RabbitMqReceiveLoop.cs) and [Service Bus processor](../src/Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection/ServiceBusClientCache.cs) | RabbitMQ couples prefetch to concurrency. Service Bus sets concurrent calls and disables automatic completion. More buffered deliveries consume memory and lock time. |

## Technical decisions and implementation checklist

### 1. Establish a repeatable baseline

- [x] Add a non-packable .NET 10 load driver under `perf/`, with a short guide, named workload profiles, fixed seeds, isolated run identifiers and machine-readable summaries. Use Direct as an in-process control. Exercise the public broker packages in separate producer and consumer processes. Keep external runs opt-in and outside ordinary unit tests.
- [x] Record commit, package and broker versions, topology, database indexes, machine limits, replica counts, concurrency, payload distribution, tracing configuration and timeouts. Use disposable resources. Redact connection details and omit payloads from reports.
- [x] Generate arrivals at a specified rate independently of completion. Record intended send time, admission delay, broker acknowledgement, handler completion and final settlement. Synchronise clocks for cross-host measurements or measure round trips from one clock. Include timed-out work in the outcome counts.
- [x] Reconcile a generated manifest of message identities and expected subscriber effects against a durable test ledger. Track duplicates by producer, message ID and subscriber. Record per-key sequence gaps, durable pending work and quarantined failures. Keep high-cardinality IDs out of metric labels.

Use these proposed test inputs. Record the measured limits separately.

| Profile | Controlled comparison |
| --- | --- |
| Dispatch | Direct control, RabbitMQ and Service Bus. Compare one command handler with events delivered to one and three independent subscriptions. Use 1 KiB and 64 KiB payloads and include a record too large for a batch. |
| Persistence | Compare no receipt, Inbox, Outbox and saga steps with two outgoing messages. Run SQL Server, PostgreSQL and MongoDB separately. Include Azure Tables for saga-only work. |
| Scaling | Use one, two and four consumer replicas sharing each logical subscription and receipt owner. Sweep one, four and sixteen workers per endpoint. Compare distributed keys with a hot key. Record total connections and per-replica saturation. |
| Overload and recovery | Ramp to the highest stable completion rate, offer twice that rate for one minute, then reduce to half. Repeat with a slow database, a broker interruption and a worker restart. Pre-age receipts so cleanup runs immediately. |

### 2. Bound admission and dependency failures

- [x] Give each broker endpoint explicit, validated limits for in-flight work, queued callers, admission timeout, rate and burst size. Allocate the process budget across endpoints. Document that adding replicas multiplies local budgets. Use a cancellable bounded wait before allocating large buffers or renting channels. Reject an exhausted queue with a distinct overload outcome. Never silently drop an accepted item.
- [x] Implement a transport-owned circuit breaker per destination. Count transient connection, timeout and throttling failures in a bounded window. Exclude caller cancellations, unroutable messages, validation errors and business exceptions. Open for a configured interval, allow one half-open probe and resume gradually on success. Use injectable time and bounded jitter. Coordinate with existing SDK retries and use phase 3 for durable retry scheduling.
- [x] Let the broker hold excess incoming work. Add opt-in prefetch controls independent of `MaxConcurrentMessages`. Validate ranges and configuration snapshots. On overload, pause intake through the receiver lifecycle, drain in-flight callbacks and resume when capacity returns. Avoid immediate reject/requeue loops and waiting indefinitely under a delivery lock. Keep settlement and shutdown able to progress even when publishers are saturated.
- [x] Publish bounded metrics for admission duration, queue depth, available permits, circuit transitions, throttling and in-flight deliveries. Test cancellation before admission, after allocation and during shutdown. Return permits exactly once on every path.

### 3. Reuse RabbitMQ publishing channels safely

- [x] Add a bounded pool to each publishing connection with an explicit disabled mode. Keep lazy connection creation. Snapshot pool size, idle expiry and rental timeout through [RabbitMQ DI](../src/Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection/Route66RabbitMqOptions.cs). Reject conflicting pool policies for one cached connection or give them distinct cache identities.
- [x] Lease a channel exclusively to one publisher. Enable publisher confirmations and confirmation tracking on every newly created channel. Await the final confirmation or return before reuse. Discard closed, faulted or uncertain channels after cancellation, nacks, timeouts or connection replacement. Invalidate rentals from prior connection generations.
- [x] Keep query channels and consuming channels outside the pool. On disposal stop new rentals, wake blocked renters, drain current operations within the shutdown budget and dispose remaining channels once. Avoid holding the pool lock while awaiting broker I/O.
- [x] Extend [channel lifecycle tests](../src/Late4dTrain.Route66.RabbitMq.Tests/RabbitMqChannelLifecycleTests.cs) with deterministic concurrent renters, stale returns, connection recovery, mandatory returns, late confirmations and disposal races. Prove the cap includes pending creations.

### 4. Add explicit broker batching

- [x] Add a separate optional batch router and neutral transport capabilities alongside [Route66Router](../src/Late4dTrain.Route66.Core/Routing/Route66Router.cs). Leave existing interfaces and single-message behaviour unchanged. Initially accept only top-level immediate sends or publishes of one contract to one route. Reject unsupported transports, active handler attempts and [outgoing capture](../src/Late4dTrain.Route66.Core/Execution/OutgoingCaptureScope.cs) before the first send. Preserve normal transactional APIs for handler, producer outbox and saga work.
- [x] Bound item count and encoded bytes. Resolve routes and validate identities, metadata and sizes before sending. Preserve an individual CloudEvent, correlation, causation and trace context per item. Split only at compatible destination, session and partition boundaries. Preserve input order within an ordered group and halt that group on uncertain progress.
- [x] In Service Bus, preflight bounded input with SDK batches, split at the encoded limit and reject an item that cannot fit an empty batch before sending any group. In RabbitMQ, use an exclusive lease for a sequence of individually confirmed publishes. Retain per-item routing and mandatory flags. Never present a group as one atomic send.
- [x] Return an indexed outcome per input with its original identity and status of confirmed, failed, unknown or unattempted. Before any send, honour cancellation normally. After partial progress, stop starting sends and preserve outcomes on the cancellation error. Retry ambiguous sends only with their original IDs and idempotent consumers.
- [x] Batch incoming retrieval through bounded prefetch while keeping one handler scope and settlement per delivery. Preserve lookup, deserialization outside the transaction, atomic reservation, callback, commit, disposal and dispatch. Keep [outbox cursor updates](../src/Late4dTrain.Route66.Outbox/OutboxDispatcher.cs) and saga checkpoints per confirmed item.

### 5. Catch up expired receipts without starving delivery

The [Inbox defaults](../src/Late4dTrain.Route66.Inbox.Extensions.Microsoft.DependencyInjection/Route66InboxOptions.cs) allow one page of 1,000 receipts per minute. The [Outbox defaults](../src/Late4dTrain.Route66.Outbox.Extensions.Microsoft.DependencyInjection/Route66OutboxOptions.cs) allow 100 every ten seconds. These are theoretical cleanup ceilings per worker before execution time. At 50 completed Outbox receipts per second, one default worker can accumulate at least `(50 − 10) × 86,400 = 3,456,000` expired receipts per day once retention elapses.

- [x] Keep manual [Inbox purge](../src/Late4dTrain.Route66.Inbox/InboxMaintenance.cs) and Outbox drain semantics. Add opt-in worker catch-up with separate purge page size, page count and elapsed-time budgets. Expose the completed purge count internally to the Outbox worker without rerunning the dispatch loop for every purge.
- [x] Continue after full pages until a short page, budget exhaustion, cancellation or store pressure. Yield between pages, stagger replicas and back off after errors. Prioritise due sends. Never purge pending, quarantined, scheduled, foreign-owner or unexpired work. Verify concurrency under receipt ID reuse.
- [x] Collect purge counts, durations and oldest expired age. Inspect provider query plans under contention before changing indexes. Keep schema changes in provider packages with independent migrations.

### 6. Validate and document the supported operating range

- [x] Update transport, provider and tuning guides with measured curves, memory and connection budgets, lock and lease sizing, fallback settings and known limits. Preserve library targets and [project separation](../README.md#project-separation). Update the solution, component metadata and dependency diagram for any project changes. Keep the load driver out of published packages.
- [x] Extend [architecture checks](../.github/scripts/tests/test_architecture.py) and [package smoke tests](../.github/scripts/smoke_packages.py) for changed boundaries. Build minimal, broker-specific and combined consumers. Confirm custom transports without batching still compile.

## Acceptance criteria

The following performance gates are proposals. Record the target workload, permitted p99 latency, hardware and tolerances before collecting comparison data.

Local comparison protocol set before measurement on 17 December 2026

- Use the same Release driver on the Phase 5 merge and the working tree. The host has an i9-13980HX with 32 logical processors. Docker Desktop has four CPUs and 4,106,866,688 bytes of RAM. The host is shared, so repeat noisy comparisons on isolated hardware before changing a default.
- Use Direct as a control. Target RabbitMQ dispatch to one subscriber with 1 KiB payloads, four workers and a pool of four. Compare with the pool disabled at the same offered rate. Warm up first, then run three pairs at a rate selected by a pilot. Include rejected, timed out and duplicate work. Require complete reconciliation, no ordering errors and p99 from scheduled arrival to effect below 2 seconds.
- Apply the 10% improvement and 5% regression tolerances below to the paired medians. Record any shorter soak or overload trials separately. A local simulator run exercises the SDK path and cannot establish Azure capacity.

1. Every expected effect is accounted for after draining. No acknowledged delivery disappears, recovery skips every durably checkpointed prefix, and no duplicate business effect occurs in the idempotent test ledger. Required ordering holds within each configured key.
2. Across three paired runs after warm-up, a candidate optimisation improves median sustainable throughput by at least 10% or reduces CPU per committed effect by at least 10% for its target workload. At the same offered rate, p99 latency stays within budget. With tuning disabled, throughput and p99 regress by at most 5% against the refreshed baseline. Investigate noise before adopting a default.
3. During a two-hour soak, all resource caps hold and median live heap in the final 15 minutes is within 10% of the first 15 minutes of steady state. Graceful shutdown leaves no queued callers, outstanding channel rentals or owned broker channels. After a crash, durable leases become eligible for recovery at expiry. At half the measured stable rate, the one-minute burst backlog drains within five minutes after dependencies recover.
4. With pre-aged receipts arriving at 50 per second and catch-up configured above that rate, expired backlog shrinks across successive measurement windows. No pending record is removed. A slow cleanup pass cannot prevent due work from running on the next sweep.

## Verification

Use xUnit theories, AutoFixture, BDDfy Given/When/Then/And fixtures and Shouldly exact exception checks. Use fake clocks, broker doubles and blocked tasks for deterministic tests. From the repository root after restore, run the following during implementation.

```sh
dotnet build src/Route66.slnx --configuration Release
dotnet test src/Route66.slnx --configuration Release --filter "Category!=Integration"
dotnet format src/Route66.slnx --verify-no-changes --no-restore
python -B .github/scripts/release.py check
python -B -m unittest discover -s .github/scripts -p "test_*.py"
python -B .github/scripts/smoke_packages.py
```

Mark external tests with `[Trait("Category", "Integration")]`. Follow [Running the tests](../README.md#running-the-tests) on isolated infrastructure. Run `dotnet test src/Route66.slnx --configuration Release --logger trx` and verify executed, failed and skipped counts for each enabled suite. Run the load driver separately and publish sanitised results, including failed runs and resource limits.

## Implementation evidence

The [load driver and comparison script](../perf/README.md) are solution projects and tooling outside the release graph. The [sizing guide](../perf/tuning.md) covers queueing, channel, lock, lease and cleanup budgets. The [local results](../perf/results/README.md) retain failed trials as well as successful measurements. The [review measurements](../perf/results/review.md) separate publisher queueing from send time and compare retained memory after full collections. The checklist above tracks implementation. The table records the performance targets and functional verification separately.

| Check | Evidence |
|---|---|
| Build and regression suite | Release build with zero warnings. 1,626 infrastructure-free tests and 1,965 full Release tests passed, including 103 required integration checks. The full run had zero skips. Formatting, release validation, 50 Python tests and smoke builds for 35 packages and 32 consumers passed. |
| Identity, ordering and settlement | All 18 dispatch combinations and 36 scaling combinations reconciled. Ordered RabbitMQ and Service Bus simulator trials passed after correcting the driver’s warm-up session identities. Oversized batches produced zero effects. |
| Paired measurements | At 50/s the pooled comparison passed, including a 19.8% saving in application CPU per effect. The original 100/s disabled p99 and one 150/s pooled p99 missed the proposed limits. In the review, all 54,000 effects reconciled. At 100/s the comparison passed. At 150/s the pool saved 14.4% CPU per effect with p99 under 26 ms, but disabled median p99 exceeded the baseline by 34.8% (5% limit). Keep the existing defaults and repeat the comparison on isolated hardware. |
| Overload | All four one-minute bursts at twice the selected reference rate drained within 14 seconds of the end of the burst. Each trial confirmed 54,000 inputs and released the publisher resources. |
| Two-hour soak | All 72,000 inputs were confirmed and settled with no duplicates. Rentals and in-flight calls returned to zero. Producer median heap rose 5.4% and consumer median heap rose 49.8%, above the 10% target. The review repeated the message count in 12 minutes on each build. After full collections, retained consumer heap changed by −1.12% on Phase 5, −0.22% with tuning disabled and +4.80% with tuning enabled. The time-based target remains open. |
| Cleanup | All 12 guarded trials reconciled their effects. At 50 inputs/s, four pages per sweep reduced 500 expired receipts to 2–46 across the three providers. A single page left 700–702. Pending and foreign work survived. No schema or index change was made. |

## Rollout, rollback and open questions

Enable one option at a time on one replica. Compare settlement errors, p99, duplicate counts, backlog age and channel churn to an unchanged replica. Stop on a correctness failure. Drain outstanding work, restore the previous configuration, then restart with single-message publishing and bounded single-page cleanup. Keep durable records and original IDs for reconciliation.

Resolve the reference machine, traffic mix, broker tiers and latency budget with deployment owners. If the environment cannot distinguish the proposed improvements from run-to-run noise, keep the feature opt-in and repeat on dedicated infrastructure. Larger prefetch, longer leases and faster cleanup can each shift pressure onto another dependency.
