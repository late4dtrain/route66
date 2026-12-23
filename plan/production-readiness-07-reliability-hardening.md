# Phase 7 — Reliability hardening

**Implemented and verified locally · 18 December 2026 · Review baseline [main at b9d36db](https://github.com/late4dtrain/route66/commit/b9d36db5de69ec5df16d770e3a80651660a69f3f)**

[Previous · Performance and capacity](production-readiness-06-performance.md) · [Next · Security and operations](production-readiness-08-security-and-operations.md)

## Objectives

Protect durable state and message identity through malformed inputs, diagnostics failures, slow sends, competing workers and rolling upgrades. Bound the time a caller waits for a broker query and the time a host waits for shutdown. Turn the failure probes from the post-Phase 6 review into repeatable tests.

The public delivery contract remains at least once. A broker can accept a send before its checkpoint is durable. Keep the original IDs for retries and require idempotency for external effects.

## Delivery order and dependencies

| Proposed PR | Deliverable | Environment |
|---|---|---|
| 7 | Correctness, retry accounting and bounded query shutdown | Local tests and containers |
| [8](production-readiness-08-security-and-operations.md) | Dependency fixes, secure configuration, bounded inspection and deployment checks | Local services, offline broker fixtures and package advisory feeds |
| [9A](production-readiness-09-production-certification.md#pr-9a-local-certification) | Release rehearsal, resilience and capacity evidence | Isolated non-Azure test host |
| [9B](production-readiness-09-production-certification.md#pr-9b-real-azure-certification) | **Final, separate PR** covering all real Azure infrastructure, cloud workflows and live verification | Dedicated Azure test environment only |

After plan approval, start from a clean, current `main`. Record the base SHA for each implementation PR and merge in order. Use the local Service Bus simulator and Azurite through 9A. Leave Terraform, Azure credentials, hosted resources and live workflows to 9B. Do not create release tags.

## Technical decisions

- Preserve [project separation](../README.md#project-separation), public interfaces, target frameworks, exact exception types and opt-in configuration. Put neutral validation, execution order and diagnostics in Core. Put durable policy and in-memory implementations in their feature runtimes. Keep database clocks, conditional writes and schema definitions in providers. DI owns settings and hosted workers.
- Add capabilities alongside existing store contracts. A configured guarantee that needs an unsupported capability must fail at registration or startup with the missing capability named. Test an existing custom store without new options.
- Use the existing [initial storage model](production-readiness-03-recoverability.md#rollout-rollback-and-risks). If new fields are needed, update the initial provider definitions and setup checks together. Use fresh isolated test schemas. No legacy pre-release migration or automatic data deletion. Preserve intentional message contract conversions.
- Begin each work item with a failing regression on the baseline. Use an injected clock, controlled completion sources and deterministic barriers for races. Keep the original external symptom in the test assertion.

## Implementation checklist

### 1. Validate identities before any irreversible work

- [x] Consolidate the checks in [batch dispatch](../src/Late4dTrain.Route66.Core/Batching/BatchDispatch.cs) and [delivery identity](../src/Late4dTrain.Route66.Core/Messaging/DeliveryIdentity.cs) into a neutral validation path. Require nonblank message and correlation IDs, well-formed Unicode and no control characters. Causation can be absent. Validate supplied causation by the same rule. Keep existing per-field and transport byte limits. Preserve valid text exactly, including case and Unicode composition.
- [x] In the [AMQP reader](../src/Late4dTrain.Route66.Core/Messaging/AmqpCloudEventReader.cs), distinguish an absent correlation attribute from a present invalid value. Only absence falls back to the message ID. Reject malformed values before a callback, receipt reservation or recovery handoff. Check both attribute spellings, native ID fallback and explicitly constructed envelopes. Preserve strict source checks on external endpoints.
- [x] Validate explicit [message metadata](../src/Late4dTrain.Route66.Core/Messaging/MessageMetadata.cs) at Direct and broker dispatch, including restored identities, [outbox capture](../src/Late4dTrain.Route66.Outbox/OutgoingBatch.cs), immediate sends, schedules, [saga sends](../src/Late4dTrain.Route66.Sagas/UnsentMessages.cs) and [deadlines](../src/Late4dTrain.Route66.Sagas/SagaContext.cs). Check uniqueness before serialization. A failed owned transaction rolls back. Borrowed operations signal failure and leave rollback to the caller.
- [x] Test two IDs containing different unpaired surrogates, valid surrogate pairs, missing and blank correlation, blank causation and IDs at size boundaries. Compare committed producer results, lookup results and replayed IDs. Verify a rejected timer leaves the previous [saga history](../src/Late4dTrain.Route66.Sagas/SagaHistory.cs) readable and the next valid delivery can continue.

### 2. Make metric emission independent of delivery

- [x] Inventory synchronous counter and histogram writes in [handler](../src/Late4dTrain.Route66.Core/Diagnostics/MessageHandlingTelemetry.cs), [processing and settlement](../src/Late4dTrain.Route66.Core/Diagnostics/MessageProcessTelemetry.cs), queries, [producer operations](../src/Late4dTrain.Route66.Outbox/ProducerOutbox.cs), [recovery sweeps](../src/Late4dTrain.Route66.Recovery/RecoveryDrain.cs), [sagas](../src/Late4dTrain.Route66.Sagas/SagaMetrics.cs) and both transports. Reuse the [guarded recording pattern](../src/Late4dTrain.Route66.Core/Diagnostics/MetricRecording.cs). Keep guards package-local where needed. Avoid cross-component friend access.
- [x] Isolate only the measurement call. Preserve the original exception, cancellation, handler result and actual broker settlement. Ensure scope and activity disposal, permit return and lease cleanup run even when observation fails. Avoid recursive logging through a failing instrument.
- [x] Inject one throwing `MeterListener` at a time on consumed, handler duration, settlement, process duration, operation count, oldest due, query and saga instruments. Compare against healthy and disabled listeners. Include a real handler failure, a failed acknowledgement, an indeterminate producer commit and a resumed recovery item. Assert exactly one settlement attempt and no additional business call.

### 3. Check committed receipts before decoding unnamed deliveries

- [x] Update [broker preparation](../src/Late4dTrain.Route66.Core/Receiving/BrokerDelivery.cs) and [handler selection](../src/Late4dTrain.Route66.Core/Handling/HandlerGroup.cs) to let participating unnamed commands and events reach the existing [execution policy](../src/Late4dTrain.Route66.Core/Execution/HandlerExecution.cs) before eager decoding. Keep the distinctions between ordinary, independent, decorated and saga-only handlers. Never branch on installed features in Core.
- [x] Use a positive committed probe to bypass decoding and invoke any registered duplicate recovery. Keep previous-ownership checks read-only. Treat an unknown or unsupported result as unproven. Preserve required-handler faults, filters, endpoint separation and the existing cache policy.
- [x] Release lookup resources, deserialize outside the transaction, reserve atomically, invoke once, commit, dispose, then dispatch. Carry an eligible decode failure to the reservation check so a concurrent commit can win. A fresh malformed input must never commit a receipt. Keep cancellation precedence.
- [x] Extend [independent receipt tests](../src/Late4dTrain.Route66.Inbox.Tests/IndependentHandlerReceiptTests.cs) with ordinary handlers on both sides of an upgrade. Cross Inbox and Outbox with command and event. Disable cache and duplicate recovery for the original reproduction. Repeat with cache, named endpoints, custom stores and a single-connection [serializer fixture](../src/Late4dTrain.Route66.Inbox.Tests/PostgreSqlSerializerTests.cs).

### 4. Renew outbox leases and account for abandoned attempts

- [x] Add optional conditional renewal and attempt tracking alongside [IOutboxStore](../src/Late4dTrain.Route66.Outbox/IOutboxStore.cs) and [IOutboxRecoveryStore](../src/Late4dTrain.Route66.Outbox/IOutboxRecoveryStore.cs). Keep existing constructors. Apply the same implementation to immediate post-commit dispatch, scheduled children and background [drains](../src/Late4dTrain.Route66.Outbox/OutboxDispatcher.cs).
- [x] Implement provider-atomic operations for in-memory, SQL Server, PostgreSQL and MongoDB stores. Match owner, receipt, current cursor, lease ID, unexpired store time and pending status. Check the live cursor after every confirmed prefix. Never renew completed, cancelled, quarantined or replaced work.
- [x] Before publishing a budgeted item, conditionally record an in-flight attempt against its cursor and lease. Keep this separate from [failure and resume history](../src/Late4dTrain.Route66.Outbox/OutboxRecovery.cs). A valid checkpoint clears it atomically. On expiry the next owner accounts for an unresolved attempt once, observes backoff and enforces the configured count and age limits before another send. An interrupted attempt can have an unknown broker outcome. Preserve its ID and expose that uncertainty for reconciliation.
- [x] Use one coordinated renewal loop per leased batch, following [incoming recovery](../src/Late4dTrain.Route66.Recovery/RecoveryDrain.cs). Start near one third of the lease duration. Serialize renewal, advancement, failure recording and final release. Enforce a finite execution budget so a stuck publisher cannot renew forever. On lost ownership stop new sends, cancel cooperatively, observe late completions and forbid stale writes. Preserve unlimited retries when no retry limit is selected.
- [x] Test a slow successful send, repeated expiry, lost renewal responses, crash before and after confirmation, cancellation during renewal, two workers and a blocked first batch followed by healthy work. Cover a multi-item batch whose cursor has already advanced. Assert a single abandoned attempt is never charged twice.

### 5. Give individual saga deadlines a recovery policy

- [x] Extend [deadline metadata](../src/Late4dTrain.Route66.Sagas/SagaDeadlines.cs) with per-generation attempt count, first failure, next eligibility, safe reason, quarantine revision and resume history. Separate these from pending outgoing sends. Validate count, age, backoff, lease and execution budgets in saga DI. Keep existing completion markers and key reuse rules.
- [x] In [maintenance](../src/Late4dTrain.Route66.Sagas/SagaRecoveryOperations.cs), account for an unresolved continuation or conversion error even when it fails before handler invocation. Quarantine an incompatible timer with a known owner and readable format. Leave unknown future formats untouched and report them. By default let another eligible deadline on the same key proceed on a subsequent sweep. Keep pending outgoing work ahead of timers.
- [x] Recompute `MaintenanceAt` from eligible deadlines, leases, marker expiry and audit retention. Exclude quarantined timers from automatic firing. Provide bounded inspection and conditional resume by instance, key, name, generation, revision and operation ID. Keep operator identity and reason. Preserve the deadline message ID. Never revive a completed, cancelled or replaced instance.
- [x] Coordinate heartbeat writes with [optimistic saves](../src/Late4dTrain.Route66.Sagas/SagaRunner.cs). Track the latest revision returned by this lease's renewal. Stop and join the heartbeat before saving. A competing business update, replacement, expired lease or lost revision invalidates the stale result. Renewal alone must never rerun the callback.
- [x] Atomically close [saga capture](../src/Late4dTrain.Route66.Sagas/SagaContext.cs) at the end of the awaited step. Reject late context operations, including sends, publication, scheduling, cancellation and lifecycle changes. Preserve the runner's internal lifecycle transition after closure. Test a captured context and a send racing closure. Document that steps must await all work.

### 6. Bound broker queries through shutdown

- [x] Add an explicit end-to-end query budget to broker settings and binding. Preserve the existing reply-only `QueryTimeout` contract. From admission through answer receiver startup, channel acquisition, publication and deserialization use a single monotonic deadline. Cap the reply wait and request TTL by the remaining budget. Fail before a send when no time remains.
- [x] In [RabbitMQ](../src/Late4dTrain.Route66.RabbitMq/RabbitMqQueryChannel.cs), signal shutdown before waiting for the publish lock. In [Service Bus](../src/Late4dTrain.Route66.AzureServiceBus/ServiceBusQueryTransport.cs), cancel only the expired caller's wait on shared startup. Release publisher capacity before waiting for an answer. Bound outstanding answers separately from send capacity.
- [x] Register [pending answers](../src/Late4dTrain.Route66.Core/Querying/PendingQueries.cs) before publication and remove the exact registration on every terminal path. Give caller cancellation precedence over timeout. Preserve overload and broker exceptions. When the shutdown budget expires, end outstanding waits, retire the affected resources once and observe late SDK results. Never retry an ambiguous query automatically.
- [x] Test blocked acquisition, ignored cancellation, late answers, deadline expiry before and after publish, cancellation concurrent with shutdown and two callers sharing one receiver. Assert exact errors, no leaked permits and no disposal deadlock.

## Acceptance criteria

| Baseline failure or fault | Evidence required to close it |
|---|---|
| Blank correlation ID on a saga start, or two invalid explicit producer IDs | No unreadable history, silently merged IDs or committed partial batch. Valid IDs survive lookup and replay byte-for-byte. |
| Listener throws before processing, after a handler or after producer commit | The control and faulted runs have identical business effects, settlement calls, observed commit outcomes and recovery progress. |
| A previous reader accepted a duplicate that the new reader refuses | All four unnamed receipt combinations acknowledge committed redelivery without decoding again. A new invalid input takes the rejection path. |
| A send always exceeds its lease with `MaxDeliveryAttempts = 1` | Under renewal the owner can record a single failure. After a lost lease the successor reconciles the attempt before sending. No tight reclaim loop or stale progress. |
| An old timer has no mapping, a newer one is valid | The first can be inspected and repaired. The second progresses once. A replaced or stale timer cannot update state. An escaped context fails visibly. |
| Publish stalls beyond a configured 30 ms total budget | A clock-driven test ends the caller within the budget, shutdown returns within its own bound, and pending answer count returns to zero. |

## Verification

Use xUnit theories, AutoFixture, BDDfy Given/When/Then/And fixtures and Shouldly exact exception checks. Extend [recovery tests](../src/Late4dTrain.Route66.Sagas.Tests/SagaDurableRecoveryTests.cs), [producer tests](../src/Late4dTrain.Route66.Outbox.Tests/ProducerCommitTests.cs), [metrics tests](../src/Late4dTrain.Route66.Core.Tests/MetricInstrumentTests.cs) and both transport suites. Repeat contested cases with two independent workers per store. Mark external tests `[Trait("Category", "Integration")]`.

### Common local checks

Run from the repository root. Reuse this sequence in Phases 8 and 9A. Run package checks after restore. Extend [architecture checks](../.github/scripts/tests/test_architecture.py) and [smoke builds](../.github/scripts/smoke_packages.py) for any new boundaries. Include minimal, custom, provider and combined consumers.

```sh
dotnet build src/Route66.slnx --configuration Release
dotnet test src/Route66.slnx --configuration Release --no-build --filter "Category!=Integration"
dotnet format src/Route66.slnx --verify-no-changes --no-restore
python -B .github/scripts/release.py check
python -B -m unittest discover -s .github/scripts -p "test_*.py"
python -B .github/scripts/smoke_packages.py
```

For the full local matrix follow [test setup](../README.md#running-the-tests). Supply only disposable RabbitMQ, SQL Server, PostgreSQL, replica-set MongoDB, Azurite and a [compatible local Service Bus simulator](../src/Late4dTrain.Route66.AzureServiceBus.Tests/README.md#test-against-a-local-simulator) through private process settings. Check endpoints resolve locally before starting. Use a fresh results directory for every run.

```sh
dotnet test src/Route66.slnx --configuration Release --no-build --logger trx --results-directory artifacts/phase7-local
python -B .github/scripts/verify_azure_test_results.py artifacts/phase7-local --integration --sql-server
```

The verifier reads local TRX files. Leave off `--azurite` when testing Service Bus locally because that flag removes the namespace requirements. Record executed, failed and skipped totals per assembly and verify every enabled provider scenario. Add required cases to the verifier and its tests. Treat missing infrastructure as incomplete coverage.

## Local verification record

Implemented on `feature/production-readiness-07-reliability-hardening` from [d8f6f7d](https://github.com/late4dtrain/route66/commit/d8f6f7d9da3a6c2d97f3fd50b239db4f7cfad076) after [the plans PR](https://github.com/late4dtrain/route66/pull/53) merged. The results below cover the local implementation on 18 December 2026.

The full Release run includes the component tests. The integration column counts the additional cases in the unfiltered run. The TRX verifier also confirmed all 115 required integration checks, including both relational stores, replica-set MongoDB, RabbitMQ, Azurite and the local Service Bus simulator.

| Test assembly | Component | Integration | Full run passed | Failed | Skipped |
|---|---:|---:|---:|---:|---:|
| AzureServiceBus | 266 | 9 | 275 | 0 | 0 |
| Core | 301 | 0 | 301 | 0 | 0 |
| Direct | 88 | 0 | 88 | 0 | 0 |
| Inbox | 221 | 60 | 281 | 0 | 0 |
| Operations | 71 | 3 | 74 | 0 | 0 |
| Outbox | 135 | 52 | 187 | 0 | 0 |
| Outbox.EntityFrameworkCore | 1 | 2 | 3 | 0 | 0 |
| Perf | 37 | 0 | 37 | 0 | 0 |
| RabbitMq | 243 | 43 | 286 | 0 | 0 |
| Recovery | 50 | 4 | 54 | 0 | 0 |
| Sagas | 345 | 174 | 519 | 0 | 0 |
| **Total** | **1,758** | **347** | **2,105** | **0** | **0** |

Both Release and Debug builds finished with zero warnings and errors. Formatting verification passed. A diagnostic comparison with a clean export of `main` showed the same 29 unmatched project metadata references on both branches. Release validation covered 35 packages across 25 components. All 51 Python tests and 32 package consumer builds passed.

### Regression evidence and follow-up

- Tests run against the pre-implementation code reproduced invalid AMQP identities, lossy producer IDs, unreadable ordinary redeliveries and 16 failures caused by throwing metric listeners. The final suite also checks that composed and decomposed Unicode IDs survive lookup and scheduled delivery unchanged.
- [Receipt tests](../src/Late4dTrain.Route66.Inbox.Tests/IndependentHandlerReceiptTests.cs) counted two read-only lookups and one atomic reservation across a fresh command and its duplicate through an opaque factory. Reusing the first factory lookup removed one redundant read. A competing commit still wins if decoding fails.
- [Lease tests](../src/Late4dTrain.Route66.Outbox.Tests/OutboxLeaseTests.cs) counted two attempt writes for the first two messages and one renewal at three seconds with a nine-second lease. A stalled renewal cannot extend the worker's authority. Reconcile `delivery_unknown` by message ID before resuming. Measure elapsed time and throughput under representative load in Phase 9A.
- [Saga tests](../src/Late4dTrain.Route66.Sagas.Tests/SagaDeadlineRecoveryTests.cs) cover a missing mapping, conditional resume, ignored renewal cancellation, step timeout and late context access. [Provider tests](../src/Late4dTrain.Route66.Sagas.Tests/SagaStateStoreContractTests.cs) exercise competing workers against each enabled store.
- [RabbitMQ](../src/Late4dTrain.Route66.RabbitMq.Tests/RabbitMqChannelLifecycleTests.Queries.cs) and [Service Bus](../src/Late4dTrain.Route66.AzureServiceBus.Tests/ServiceBusQueryLifetimeTests.cs) tests exercise 30 ms deadlines with controlled clocks. Shutdown can retire a stalled resource. A pre-publication timeout leaves the RabbitMQ destination circuit available.
- Fresh relational Outbox schemas include `attempt_data`. No schema upgrade runs automatically. Review the [Outbox capability requirements](../src/Late4dTrain.Route66.Outbox/README.md#renewable-leases) and [timer policy](../src/Late4dTrain.Route66.Sagas/README.md#recover-a-failed-deadline) before enabling workers. Real Azure provisioning and live tests remain exclusive to Phase 9B.

### Review against main

The review covered the complete working tree against `d8f6f7d`, including untracked source and test files. The fixes below were rechecked in both the component and full local test runs.

- **High.** The [deadline maintenance index](../src/Late4dTrain.Route66.Sagas/SagaHistory.cs) now defers competing timer claims and cleanup for a key while its lease is active. The [Outbox dispatcher](../src/Late4dTrain.Route66.Outbox/OutboxDispatcher.cs) now includes saved-contract conversion in the delivery budget and checks cancellation before publication. [Service Bus answer startup](../src/Late4dTrain.Route66.AzureServiceBus/ServiceBusAnswerReceiver.cs) runs independently so the first caller can cancel even when the SDK blocks synchronously.
- **Medium.** Receipt lookup honours cancellation. Removing the last optional subscriber preserves historical duplicate detection without reserving fresh events. Tests cover failed acknowledgements with a throwing listener on each broker. The query timer now respects the remaining budget and a late response cannot replace the caller's measured outcome.
- **Medium.** Malformed Unicode cannot collapse into a replacement character in storage keys or operator audit text. A corrupt producer ledger cannot prove a commit. The saga worker preserves caller cancellation during renewal and rejects a zero-attempt quarantine before writing a resume audit.
- **Verification.** The [integration verifier](../.github/scripts/verify_azure_test_results.py) requires all eight single-connection PostgreSQL serializer cases individually. A missing command or event case for either receipt store fails the check.

## Rollout, rollback and risks

- [x] Document each new option, its default and units, required store capabilities and a safe deployment example. Record the additional lookup and renewal operations for Phase 9A.
- [x] Review tracked and untracked changes against `main`, recheck fixes and record the redacted results in this plan.
- [ ] Rehearse one replica first. Verify fresh provisioning, inspect invalid records without rewriting them, and keep old message readers available through the retry window. Never let an older worker overwrite a format it cannot read.
- [ ] On failed reconciliation, pause intake, preserve outstanding work and audit state, and stop new writers. Roll back only to readers compatible with the stored format. Otherwise retain a compatible drain worker and fix forward.
- **Open decisions.** Choose production lease and execution budgets from measured handler times. Decide whether particular workflows require strict timer ordering. Require explicit policy for those workflows before enabling independent timer progress.
