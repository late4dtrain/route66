# Phase 8 — Security and operational hardening

**Proposed · 18 December 2026 · Review baseline [main at 28dc50c](https://github.com/late4dtrain/route66/commit/28dc50c944f00eeca3f5540eb7b3768766928dbe)**

[Previous · Reliability hardening](production-readiness-07-reliability-hardening.md) · [Next · Production certification](production-readiness-09-production-certification.md)

## Objectives

Remove the known dependency exposure, make unsafe broker configuration detectable before deployment, detect persistent receive failures and let operators find and repair failed work without scanning an entire store. Make secure configuration easy to verify in a clean consumer.

**PR boundary.** Start after [Phase 7](production-readiness-07-reliability-hardening.md) merges. Use local packages, Docker, the Service Bus simulator, Azurite, offline management snapshots and mock credentials. A current package advisory feed is the only online service needed for the audit apart from normal package restore and CI. Keep all real Azure provisioning, live management calls, identity tests, remote state and cloud workflow changes in the [final 9B PR](production-readiness-09-production-certification.md#pr-9b-real-azure-certification). No release tags.

## Dependencies and technical decisions

| Input | Decision |
|---|---|
| Phase 7 | Use its guarded instrumentation, query lifetime rules, stable work identities, conditional resume semantics and timer quarantine metadata. |
| [Operations](production-readiness-05-operations.md) | Keep liveness independent of dependencies. Readiness uses cached observations. Keep management private, read-only by default and explicitly scoped to an owner and endpoint. |
| [Package boundaries](../README.md#project-separation) | Keep broker administration outside Core. Observations must work without installing a transport, store or recovery package. Adapters depend on the feature they expose. |
| [Release process](../README.md#releasing) | Check the project graph, packed dependency graph and consuming application independently. Preserve framework targets and existing public interfaces. |
| Storage | Store contracts and in-memory semantics belong to runtimes. Provider projects own indexes, clock and query details. Update fresh storage definitions if needed. No legacy schema upgrade or silent reinitialisation. |

## Implementation checklist

### 1. Resolve the dependency finding and prevent recurrence

- [ ] Reproduce the audited graph from a clean restore and a locally packed [Azure Tables provider](../src/Late4dTrain.Route66.Sagas.AzureTableStorage/Late4dTrain.Route66.Sagas.AzureTableStorage.csproj). At review, `Azure.Data.Tables` 12.13.0 led a .NET Standard 2.1 consumer to `System.Text.Json` 10.0.10. The .NET 10 executable loaded its platform copy at 10.0.16. Keep the two results separate.
- [ ] Recheck [CVE-2026-128145](https://github.com/advisories/GHSA-jhxf-6qff-p2jg) and [CVE-2026-136570](https://github.com/advisories/GHSA-mr7c-36pq-2g89) and any newer advisories. The original fixes begin at 10.0.16 for the 10.x line. Prefer a compatible upstream dependency upgrade. If the vulnerable minimum remains, declare an explicit patched dependency in the affected provider and verify it flows through its NuGet metadata. Avoid raising unrelated packages' version floors.
- [ ] Extend [package smoke tests](../build/smoke_packages.py) with a minimal `netstandard2.1` compile consumer and `net10.0` executable using the packed provider. Inspect the generated dependency metadata and restored assets. Record the runtime assembly actually loaded. Include a consumer combining storage, message serialization, Sagas and Outbox. Verify lower framework targets, no downgrades and no unwanted provider drivers.
- [ ] Add a machine-readable audit to [component CI](../.github/workflows/component-tests.yml). Cover direct and transitive packages in the solution and clean package consumers. Evaluate severity explicitly. A successful CLI exit alone is insufficient. Document the SDK, feed, timestamp, project, target, package, dependency path and advisory IDs. Test a synthetic vulnerable graph, a fixed graph, missing projects, malformed output and an unavailable feed.
- [ ] Fail the online release-readiness check for unresolved high or critical findings or an incomplete audit. Keep the offline release graph and consumer checks usable without a feed. Preserve the last audit result separately from offline checks. Update the package version table. Carry the audit into the release workflow only in 9B if that workflow needs edits.

### 2. Make trusted query reply routes explicit

- [ ] Reuse [QueryReplyPolicy](../src/Late4dTrain.Route66.Core/Querying/QueryReplyPolicy.cs) and the existing [RabbitMQ](../src/Late4dTrain.Route66.RabbitMq/README.md) and [Service Bus](../src/Late4dTrain.Route66.AzureServiceBus/README.md) reply settings. Provide an explicit strict registration option with equivalent fluent and configuration validation. Require an allowlist or a deny-all policy on untrusted receiving routes that can issue replies. Snapshot settings and fail startup on contradictions.
- [ ] Validate the destination and session before query deserialization, handler execution, sender allocation or publication. Include [unknown types on unnamed routes](../src/Late4dTrain.Route66.Core/Receiving/ReceivedMessageProcessor.cs) that can produce failure answers. Keep event-only named endpoints isolated. Preserve expected behavior for trusted registrations without strict mode and explain the risks of raw exception replies.
- [ ] Check exact queue names, allowed direct reply-to addresses and session rules. Reject blank, oversized or malformed values. Fail closed if the policy throws. A failure mapper that throws or returns invalid text must produce the safe public error. Never include internal exception text or the submitted address in denial responses.
- [ ] Exercise both transports with valid, invalid and missing reply metadata, a removed reply queue, a late answer and cancellation. Assert no sender or cache growth for rejected destinations, no handler activation and one appropriate settlement. Verify that one rejected request cannot block an authorised query.

### 3. Verify the intended broker topology

- [ ] Extend the [manifest and verifier](../build/verify_broker_routes.py) with a versioned detailed queue description. Continue to parse the existing version 1 name lists as presence checks. State which properties were checked. Reject duplicate or conflicting declarations, unsupported versions and invalid combinations before any request.
- [ ] For RabbitMQ verify exact virtual host, queue name, durability, auto-delete, queue type, effective dead-letter exchange and routing key when required. Check exchange type, binding pattern and dead-letter destination. Reconcile explicit arguments with effective broker policies. Treat unobservable required settings as unverified. Require quorum where the selected scheduling or delivery policy depends on it.
- [ ] For Service Bus verify entity identity, active status, queue session mode for answer queues, required subscription sessions and type, alias and subject rules. Include negative fixtures for a mismatched namespace, disabled queue, missing filter, incomplete page and sessionless answer queue. Use sanitised offline snapshots exclusively for Azure management responses.
- [ ] Extend [verifier tests](../build/test_verify_broker_routes.py), [example manifests](../build/fixtures/broker_routes) and the [deployment guide](../build/broker-routes.md). Reproduce the previously accepted non-durable auto-delete classic queue without a dead-letter exchange. Cover policy-supplied settings and denied reads. Keep the verifier read-only. Put synthetic publishing in the separate Phase 9 exercise.

### 4. Distinguish a running receiver from a healthy receive path

- [ ] Extend the [Service Bus receive loop](../src/Late4dTrain.Route66.AzureServiceBus/ServiceBusReceiveLoop.cs) with a bounded record of consecutive receive or connection errors, first failure time and last positive recovery evidence. Keep handler failures, settlement errors and expected cancellation separate. A single transient error must not force processor recreation.
- [ ] Expose an optional neutral probe or additive snapshot data to [OperationsMonitor](../src/Late4dTrain.Route66.Operations/OperationsMonitor.cs). Preserve custom receiver probes. Decide persistent failure by configured duration and recurrence. Apply recovery grace once per continuous interruption, even when the error changes. A required component becomes unhealthy when that bound expires. Optional components degrade. Liveness remains independent.
- [ ] Document what clears the fault, including successful intake or an independent verified receive probe after a quiet restart. An unchanged SDK running flag or successful depth read cannot clear persistent receive failure alone. A quiet healthy queue must not become unhealthy merely because no messages arrive. Keep health endpoints free of synchronous broker I/O.
- [ ] Extend [receiver lifecycle](../src/Late4dTrain.Route66.AzureServiceBus.Tests/ServiceBusReceiverLifecycleTests.cs) and [observation tests](../src/Late4dTrain.Route66.Operations.Tests/ObservationTests.cs) using injected clocks and SDK doubles. Cover sustained errors while the processor reports active, flapping failures, stale observations, recovery, shutdown and a stalled external probe. Confirm one active subscription after recovery.
- [ ] Update [metrics and alerts](../docs/operations) and the [runbook](../docs/operations.md). Keep labels bounded by configured aliases. Document the maximum detection time from error threshold, polling, grace and scrape intervals. Include sample cases for missing exporters, healthy idle receivers and persistent faults.

### 5. Bound store reads and preserve progress

- [ ] Replace owner-wide scanning in [recovery management](../src/Late4dTrain.Route66.Recovery/RecoveryManagement.cs) with an optional endpoint-scoped query alongside [IRecoveryStore](../src/Late4dTrain.Route66.Recovery/IRecoveryStore.cs). Project the trusted endpoint ID on every insert and conditional transition. Index owner, endpoint, quarantine status and stable key in SQL Server, PostgreSQL and MongoDB. Implement equivalent in-memory behavior. Validate actual query plans before finalising indexes.
- [ ] Filter at the store, fetch bounded metadata pages and load a full record only when required. Recheck ownership, revision, status and endpoint before returning it. Cursors must be exclusive, opaque to callers and bound to the authorised scope. Never return another endpoint's key. Give a custom store without this capability an explicit unsupported result for bounded administration or a documented bounded fallback.
- [ ] Replace the growing requested count in [saga resends](../src/Late4dTrain.Route66.Sagas/SagaUnsentMessageResender.cs) with provider-native keyset paging beside [ISagaOutboxQuery](../src/Late4dTrain.Route66.Sagas/ISagaOutboxQuery.cs). Keep the same age cutoff throughout a pass. Rotate names and resume after the last scanned key, including blocked, foreign or unreadable rows. Wrap safely after exhaustion. Preserve duplicate recovery's targeted lookup.
- [ ] Bound [saga inspection](../src/Late4dTrain.Route66.Sagas/SagaRecoveryOperations.cs) and timer listing independently. Use provider order for continuation, account for empty physical pages and keep the distinction between maintenance, pending sends and quarantined timers. Include Azurite in paging tests. Enforce configured page, record and elapsed-time budgets even when the requested result page cannot be filled.
- [ ] Seed sparse fixtures with many pages of another endpoint's work and blocked sagas ahead of one eligible item. Count actual store reads, payload loads, records visited, peak buffered rows and time per sweep. Test cancellation, restart, insert/delete between pages and cursor misuse. Require eventual progress across sweeps and no writes to ineligible rows.

### 6. Make operator repair consistent across features

- [ ] Define an operator capability table in the runbook. Inbox supports receipt health and maintenance. Incoming recovery supports list, preview, resume and controlled dead-letter import. Outbox and Sagas support their own quarantines, including Phase 7 timers. Never invent a replay action for an Inbox receipt.
- [ ] Reuse the [management contracts](../src/Late4dTrain.Route66.Operations/Management/ManagementContracts.cs) and [recovery bridge](../src/Late4dTrain.Route66.Operations.Recovery/RecoveryManagementEndpoint.cs). Provide a common inspection procedure with opaque IDs and metadata-only previews. Keep feature APIs usable independently. If a single HTTP interface is required, use separate opt-in adapters for Outbox and Sagas and keep ASP.NET Core independent of providers.
- [ ] Before enabling any additional remote mutation, persist the authenticated actor, owner, target, revision, operation ID, validated reason and decision in the same conditional write as resume. Repeating an identical request after a lost response returns the original decision. Changed parameters or a stale revision must conflict. Apply per-feature ID and length rules. Return acceptance separately from delivery completion.
- [ ] Extend [authorisation](../src/Late4dTrain.Route66.Operations.Tests/Management/AuthorizationTests.cs), [HTTP](../src/Late4dTrain.Route66.Operations.Tests/Management/HttpTests.cs) and [incident tests](../src/Late4dTrain.Route66.Operations.Tests/Management/IncidentTests.cs). Deny cross-owner and cross-endpoint access without disclosing existence. Exercise restart after acceptance, two concurrent requests and one unavailable provider. Keep import restricted to the configured incoming source.

## Acceptance criteria

| Decision | Required evidence |
|---|---|
| Is the dependency fixed? | A current transitive audit and both clean consumer checks pass. A known affected fixture fails CI and a feed failure is visible. |
| Can an untrusted message redirect a reply? | Denied queries and unknown contracts cannot allocate a sender or cause an unapproved reply. Approved callers receive only mapped errors under strict mode. |
| Can an invalid deployment pass the detailed checks? | Missing, mismatched and unverifiable required properties produce nonzero results with a redacted reason. Compatible fixtures pass. |
| Can persistent failure look healthy? | A mandatory receiver with repeated receive failures becomes unready within the configured bound. One transient error and healthy idle time remain tolerated. |
| Does a small request cap actual work? | Store calls and rows stay within the declared budgets. The valid item behind blocked pages progresses. No foreign cursor or payload leaks. |
| Can a repair be repeated safely? | One durable authorised decision survives restart. A different actor, scope or stale request cannot apply it again. Uninstalled adapters add no dependencies. |

## Verification

Run the [common local checks](production-readiness-07-reliability-hardening.md#common-local-checks) with a fresh Phase 8 TRX directory. Keep the full local simulator matrix separate from the online package audit. Run these additional checks from the repository root after restore.

```sh
dotnet nuget why src/Route66.slnx System.Text.Json
dotnet list src/Route66.slnx package --vulnerable --include-transitive --no-restore --format json
python -B build/verify_broker_routes.py build/fixtures/broker_routes/required.json --snapshot build/fixtures/broker_routes/observed.json
python -B -m unittest discover -s build -p "test_verify_broker_routes.py"
```

The snapshot command checks the existing example. Add the new detailed fixture pairs to the Python suite. Record the verified graph, redacted audit summary, probe timing, query plans and incident outcomes. Never upload raw management responses, credentials, token values or payloads.

## Rollout, rollback and open decisions

- [ ] Verify new boundaries in [architecture tests](../build/test_architecture.py). Update solution metadata, component versions, dependency diagram and consumer examples together if adding adapters. Review the full diff against the Phase 7 merge.
- [ ] Introduce detailed checks in reporting mode, fix drift and then make required checks blocking. Observe health transitions before connecting readiness to routing. Enable inspection first and writes only after the incident exercise succeeds.
- [ ] If repair controls fail, remove write routes, preserve accepted decisions and reconcile outstanding work. Revert probe thresholds independently. Never fall back to an affected dependency or relax reply policy on an untrusted route to restore service.
- **Decisions for operators.** Select trusted reply destinations, required components, polling and paging budgets, audit retention and whether shared HTTP adapters are needed. Do not delay release for a graphical dashboard. Historical replay and a hosted schema registry remain separate product decisions.
