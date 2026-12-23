# Phase 3 of 6 — Recoverability

**Implemented and verified locally · 17 December 2026 · Based on `main` at `9461045` after [PR #48](https://github.com/late4dtrain/route66/pull/48)**

[Previous · Reliable publishing](production-readiness-02-reliable-publishing.md) · [Next · Event architecture](production-readiness-04-event-architecture.md)

## Objectives

Recover from a multi-hour dependency outage without holding a broker delivery open, repeating an entire saga batch or losing the evidence needed to repair one failed event. Keep the delivery guarantee at least once. A business effect at an external service still needs its own idempotency key.

The first end-to-end scenario is an order projection that fails because its database is unavailable. A second service has already handled the event. After a restart, only the failed consumer should retry. After exhausting the configured budget, an operator should be able to inspect the failure and resume it once the database is healthy.

## Dependencies and boundaries

- [Phase 1](production-readiness-01-correctness.md) supplies verified saga identity, receiver lifecycle and settlement outcomes. [Phase 2](production-readiness-02-reliable-publishing.md) defines the ordinary, producer and scheduled outbox records. The saga checkpoint work can start separately once the identity design is stable.
- [Local retry](../src/Late4dTrain.Route66.Core/Recoverability/HandlerRecovery.cs) waits inside one delivery. [Broker processing](../src/Late4dTrain.Route66.Core/Receiving/ReceivedMessageProcessor.cs) maps permanent failures to rejection. Preserve those defaults, exception types, Direct behaviour, query replies and host cancellation.
- [OutboxDispatcher](../src/Late4dTrain.Route66.Outbox/OutboxDispatcher.cs) advances one position at a time. [Saga sends](../src/Late4dTrain.Route66.Sagas/UnsentMessages.cs) checkpoint each confirmed head independently. Each feature owns its transaction, retry state and recovery operations.
- Use the `Recovery` runtime for deferred **incoming** work with Core as its only Route66 dependency. Put the worker and registration in its DI package and drivers, initial schema and locks in its providers. Implement memory for deterministic tests and PostgreSQL as the first durable reference, then SQL Server and MongoDB against the same contract suite. Existing Outbox and Sagas own their outgoing failure state. No runtime depends on a sibling runtime.
- [Phase 4](production-readiness-04-event-architecture.md) will extend the stable endpoint identifier to isolated handler groups. [Phase 5](production-readiness-05-operations.md) presents the inspection and replay capabilities in an authorised management API.

## Technical decisions

### Durable handoff and replay

Use one stable, explicitly configured logical endpoint ID per participating queue or subscription. Scope the recovery key to consumer source, endpoint ID and existing producer source plus message ID. Use a versioned, unambiguous encoding and persist the raw identity tuple for replay. Keep the recovery key independent of the receipt key format, including after phase 4 enables isolated handlers. Never derive this ID from credentials, a replica or an ephemeral queue name.

| Outcome at the receiver | Required action |
| --- | --- |
| Successful or duplicate | Preserve existing acknowledgement or completion, including recovery of earlier committed sends. |
| Local attempts exhausted on a retryable handler error | With durable retry enabled, persist the full delivery and due time, confirm commitment, then settle the original. Release the consumer slot. |
| Unknown commit result, store unavailable or shutdown before handoff | Leave the original eligible for broker redelivery. Resolve uncertain ownership by the same key. Never acknowledge based only on a memory buffer. |
| Malformed envelope, explicit dead letter or permanent error | Retain existing rejection behaviour. A native dead-letter source must be provisioned for later import. |
| Retry already scheduled or quarantined for the same delivery | Verify the durable record matches before settling the extra copy. Do not increment attempts, reset its due time or run a handler. Quarantine conflicting content under a reused identity. |
| Worker replay succeeds, fails temporarily or fails permanently | Conditionally mark completed, reschedule with jitter, or quarantine. A replay has no live broker delivery to settle. |

The receiver must copy body bytes before the broker callback returns. Store original type, content type, producer source, ID, time, correlation, causation, trace context, endpoint, attempt count, first failure, next due UTC, lease token and expiry, revision, bounded error code and payload digest. Keep provider-owned payloads private. Index due records by owner, status, next attempt and a stable tie-breaker. Retain completion markers for a configured redelivery window. Purge only completed, expired work.

Replay through the registered incoming processor for the original endpoint. Never republish a failed subscription event to its topic or exchange. Preserve lookup, deserialization outside the transaction, reservation, callback, commit, disposal and outgoing dispatch. A durable retry starts a fresh scope. A committed receipt can still trigger independent recovery. No new retry record may be created recursively by a worker replay.

### Failure states and ownership

Use `pending → leased → completed`, with conditional transitions from `leased` to `pending` with a future due time or `quarantined`. A successful lease acquisition increments a fencing token. A stale token cannot advance work, record a failure or clear a newer lease. Persist a bounded attempt count and elapsed-time limit. A failed store write must leave a retrievable record. Define one delayed attempt as one worker invocation including its local retry budget. Track interrupted attempts separately and bound repeated crashes by maximum age.

An operator may resume quarantined work using its current revision, an operation ID and a reason. Keep prior attempts and history. Resume starts a bounded new budget with the same message identity. Refuse stale, active, completed, foreign or ambiguous requests. The same operation ID returns the previous result. No automatic payload rewriting or deletion.

## Implementation checklist

### 1. Capture failure classification and establish the store

- [x] Characterise [current handler recovery](../src/Late4dTrain.Route66.Core.Tests/ReceivedMessageRecoverabilityTests.cs) with local retries on and off, predicate failure, explicit rejection, cancellation and failed settlement. Add a fake clock and a delivery recorder.
- [x] Add an opt-in, transport-neutral way for the receive adapter to distinguish exhausted retryable handler failures from permanent results. Existing execution policies run within the handler boundary and cannot safely own post-disposal settlement. Preserve `ProcessAsync` for existing callers. Restrict the new path to broker commands and events. Keep transport-specific settlement in each receive loop.
- [x] Implement store capabilities for lookup, insert-if-absent, due claims, renewal, completion, deferral, quarantine, listing and conditional resume. Test two replicas, lease expiry and ambiguous writes. Validate retry counts, age, backoff, jitter, claim limits, stable endpoint identity and retention at startup. Reject durable mode on a volatile store outside explicit test configuration.
- [x] Add a DI-hosted bounded worker and a manual drain entry point. Make startup fail visibly for missing recovery configuration. Report removed endpoints as blocked work and prevent a new endpoint from silently inheriting it.

### 2. Recover outgoing work without sending the successful prefix again

- [x] Extend [outbox persistence](../src/Late4dTrain.Route66.Outbox/IOutboxStore.cs) through optional capabilities. Persist failure metadata and the conditional transition in one write. Retain `NextIndex`, lease fencing, original scheduled due time, producer operation association and IDs. Keep quarantined work out of claims and expiry cleanup. Preserve fixed-delay behaviour when the capability is disabled.
- [x] Change [saga dispatch](../src/Late4dTrain.Route66.Sagas/UnsentMessages.cs) to send the head, then checkpoint exactly that ID against the observed version before attempting the next. If [Direct re-entry](../src/Late4dTrain.Route66.Sagas/OutboxDelivery.cs) appends work, reload and verify owner, instance and head ID. Retain the latest state, history and appended tail. On conflict, stop and reload. Never trim a different batch.
- [x] Apply the same head eligibility check in [normal dispatch](../src/Late4dTrain.Route66.Sagas/SagaRunner.cs), [duplicate recovery](../src/Late4dTrain.Route66.Sagas/SagaMessageRecovery.cs) and the [resender](../src/Late4dTrain.Route66.Sagas/SagaUnsentMessageResender.cs). A duplicate only drains its matching input prefix. Require an exact `InputReceipt` on every envelope. Preserve causation as message metadata. Block following steps on a quarantined head with a visible reason, without spinning or starving other keys.
- [x] Version saga failure fields and conditional updates. Guard replay, quarantine and terminal deletion with the record version. Test [Azure Tables limits](../src/Late4dTrain.Route66.Sagas.AzureTableStorage/README.md#limits), JSON escaping, stale versions and pages containing only blocked entries.

### 3. Make workflow timing explicit

- [x] Offer an opt-in policy for missing state on non-start mappings. Retain the current logged skip by default. Allow bounded deferral through the incoming recovery path or explicit rejection. A deferred step must fail before the ordinary receipt commits. Require a valid retry destination and document how shared subscribers may repeat effects.
- [x] Add an optional completion marker keyed by saga identity and instance with expiry and retained delivery keys. Suppress an old duplicate start while permitting a new business instance under an explicit reuse rule. Preserve final unsent work first. Prevent an old deadline or duplicate from mutating a replacement.
- [x] Store named deadlines with instance, generation, due UTC and stable delivery ID atomically with saga state. Claim due deadlines through a Sagas worker and run a registered continuation through normal scope and version checks. Cancel or replace by advancing the generation. Ignore stale timers. Keep [existing immediate scheduling](../src/Late4dTrain.Route66.Sagas/ISagaContext.cs) compatible. Do not introduce a cross-store transaction.

### 4. Import dead letters and expose recovery operations

- [x] Add broker-owned adapters for an explicitly configured RabbitMQ dead-letter queue and a Service Bus queue or subscription dead-letter source. Use a bounded, explicit import that durably quarantines before acknowledging the source. A failed handoff leaves the source recoverable. Validate original destination mapping and prevent loops. Park unreadable records for inspection with a bounded opaque reference if their identity is unavailable.
- [x] Expose paged summaries, conditional resume, preview and audit outcomes in the owning packages. Emit bounded reason codes, attempt counts, oldest due age and lost leases. Supply a recovery runbook covering missing routes, invalid contracts, outages and reconciliation of effects before replay.
- [x] Add projects and `Route66Component` metadata to the [solution](../src/Route66.slnx). Extend [architecture checks](../.github/scripts/tests/test_architecture.py), [consumer builds](../.github/scripts/smoke_packages.py), [integration verification](../.github/scripts/verify_azure_test_results.py) and package diagrams. Check minimal Direct, one recovery provider and combined broker, receipts and sagas. Preserve existing targets and production friend boundaries.

## Acceptance criteria

| Fault injected | Observable result |
| --- | --- |
| Crash immediately before and after durable handoff | The broker or the store retains the event. Repeated handoff yields one recovery record. |
| One original delivery, two local retries and two delayed attempts with the same local budget | Under continuous handler failure and no crashes, exactly nine handler calls, then one quarantine. The waiting period holds no broker slot. |
| A succeeds, B fails repeatedly, C is pending | After A's checkpoint only B retries. C waits. Resume sends B and C in order with original IDs. A crash before checkpoint may repeat A. |
| Two workers and a late lease owner | Only the current lease can commit progress. An idempotent consumer applies one business effect. |
| Payment arrives before order, deadline races cancellation, old start returns | Opt-in deferral advances after state exists. Expired or replaced timers and protected duplicate starts produce no new effect. |
| Two subscribers and one imported dead letter | Only the failed endpoint runs again. A repeated import or repeated resume does not create another job. |

## Verification

Extend [Direct re-entry tests](../src/Late4dTrain.Route66.Sagas.Tests/SagaDirectOutboxTests.cs), [prefix recovery](../src/Late4dTrain.Route66.Sagas.Tests/SagaRecoveryPrefixTests.cs), [terminal redelivery](../src/Late4dTrain.Route66.Sagas.Tests/SagaTerminalRedeliveryTests.cs) and [shared receipt recovery](../src/Late4dTrain.Route66.Inbox.Tests/SagaReceiptRecoveryTests.cs). Use xUnit theories, AutoFixture, BDDfy Given/When/Then/And and Shouldly with exact exception types.

```sh
dotnet build src/Route66.slnx --configuration Release
dotnet test src/Route66.slnx --configuration Release --filter "Category!=Integration"
dotnet format src/Route66.slnx --verify-no-changes --no-restore
python -B .github/scripts/release.py check
python -B -m unittest discover -s .github/scripts -p "test_*.py"
python -B .github/scripts/smoke_packages.py
```

Mark external tests `[Trait("Category", "Integration")]`. On isolated infrastructure run `dotnet test src/Route66.slnx --configuration Release --logger trx --results-directory test-results`. Follow the [integration workflow](../.github/workflows/integration-tests.yml) to verify each enabled suite ran, including both brokers, provider restarts and two replicas. Record executed, failed and skipped counts. Ordinary tests need no credentials.

## Local verification record

| Area | Result on 17 December 2026 |
| --- | --- |
| Build and component tests | The Release build produced zero warnings or errors. All 1,134 component tests passed. Formatting verification found no changes across 722 files. |
| Full Release suite | All 1,442 tests passed across nine assemblies, including 308 integration tests. Zero failed or skipped. All 82 required integration checks passed. |
| Incoming recovery | The [store contract](../src/Late4dTrain.Route66.Recovery.Tests/RecoveryStoreTests.cs) verified nine handler calls before quarantine, conditional resume, fresh scopes, duplicate handoff, retention, lease renewal and stale writes across memory, PostgreSQL 17, SQL Server 2022 and MongoDB 7. [Fault injection](../src/Late4dTrain.Route66.Recovery.Tests/HandoffTests.cs) covered interrupted writes, timeouts, cancelled sweeps, conflicts, expired acknowledgements and missing endpoints. |
| Broker checks | A [RabbitMQ 4.4 worker](../src/Late4dTrain.Route66.RabbitMq.Tests/RabbitMqRecoveryBrokerTests.cs) retried a failed endpoint without publishing another copy to the exchange. RabbitMQ and the [local Service Bus simulator](../src/Late4dTrain.Route66.AzureServiceBus.Tests/ServiceBusRecoveryNamespaceTests.cs) verified interrupted dead-letter imports. Both the queue and subscription cases ran. |
| Outgoing recovery | [Outbox tests](../src/Late4dTrain.Route66.Outbox.Tests/OutboxRecoveryTests.cs) and the live provider suites protected successful prefixes, scheduled children, quarantine and conditional restart. [Saga tests](../src/Late4dTrain.Route66.Sagas.Tests/SagaDurableRecoveryTests.cs) exercised Direct re-entry, deadlines, cancellation, completion markers and stale workers. [Mixed handlers](../src/Late4dTrain.Route66.Inbox.Tests/SagaDeferralTests.cs) verified rollback before deferral. The Azure Tables checks used Azurite. |
| Packaging | All 44 Python tests passed. The package smoke test validated 31 MIT packages, 22 component versions and 24 consumer builds, including the combined broker and persistence configuration. |

See the [recovery runbook](../src/Late4dTrain.Route66.Recovery/README.md#recovery-runbook). Live Azure services were outside the local verification environment. Saga deadlines use a two-minute lease. Saga resume audit entries expire seven days after resume, with cleanup deferred while sends remain pending.

### Review against main

- [Worker replay](../src/Late4dTrain.Route66.Recovery.Tests/HandoffTests.cs) now parks events that have lost their subscriber, honours a reduced retry limit after restart and refuses to confirm a mismatched or damaged record. [Receipt tests](../src/Late4dTrain.Route66.Recovery.Tests/ReplayReceiptTests.cs) verified that a lost completion checkpoint allows duplicate recovery without repeating the committed effect.
- [Outbox recovery](../src/Late4dTrain.Route66.Outbox/README.md#quarantine-and-resume) checks the payload digest, cursor and schedule before another send. Quarantine pages keep the stored ID even when the recovery data is invalid. [Saga recovery](../src/Late4dTrain.Route66.Sagas.Tests/SagaDurableRecoveryTests.cs) also checks pending receipts after history eviction, isolates unreadable records and protects deadlines and completion markers from missing timestamps.
- [Service Bus registration](../src/Late4dTrain.Route66.AzureServiceBus.Tests/ServiceBusRecoveryTests.cs) rejects competing receivers for one subscription path. The [RabbitMQ broker tests](../src/Late4dTrain.Route66.RabbitMq.Tests/RabbitMqRecoveryBrokerTests.cs) verified both pre-existing and automatically provisioned custom dead-letter queues.
- The first review run reported a 404 during topic cleanup on the local Service Bus simulator. The fixture now verifies that the entity is absent before accepting a failed delete. The complete rerun passed with the delivery assertions unchanged.

## Rollout, rollback and risks

Provision the initial schemas in fresh storage. The pre-release saga and outbox layouts now include recovery metadata. Setup does not upgrade incompatible development tables. Verify the same policies, source, endpoints and store on every replica. Start with one consumer and reconcile broker counts, recovery backlog and business effects. Pause new handoffs before rollback. Drain eligible items, preserve quarantines and completion markers and keep a worker that understands all saved states.

The main trade-offs are extra saga writes, sensitive retained payloads and duplicates between a broker confirmation and its checkpoint. Set payload and retention limits per deployment. Confirm the maximum outage window, acceptable terminal key reuse and data retention with the service owner before enabling the optional policies.
