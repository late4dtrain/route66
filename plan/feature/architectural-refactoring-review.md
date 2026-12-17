# Route66 architectural refactoring review

**17 December 2026** · [Approved design](architectural-refactoring.md) · [First-time setup](../../README.md#before-the-first-delivery)

The branch `feature/architectural-refactoring` starts at `bbff5cb`, the pulled revision shared by local `main` and `origin/main`. The 12 commits form one proposed PR. The last commit contains this record. Use `git log --reverse --oneline main..HEAD` to locate each revision.

## Scope and decisions

Core selects one execution policy for a handler group. It keeps broker cache and body reads local to a delivery, preserves ordered recovery and validates explicit outcomes. The policy owns its transaction. An independent handler manages its own work. Immediate sends and publishes use a router-bound capture. Queries, scheduling and cancellation of scheduled messages retain their existing semantics.

The six new packages are Inbox and Outbox DI, plus each feature's SQL Server and PostgreSQL providers. Each runtime depends only on Core within Route66. Three production friend declarations remain, each for the runtime's own registration assembly within the same release component. Shared ADO.NET code is compiled into the providers. No additional runtime package is required.

These contracts define the initial public API. All comparisons in this review use development revisions from the repository. Each feature uses one explicit store. Multiple saga mappings can share it. The revised SQL Server Outbox provisioning step can restore missing indexes. The refactor preserves the table layouts, receipt keys, stored batches, saga state and wire formats exercised by the development fixtures. Azure Tables remains saga-only. The single-entity saga model cannot guarantee atomicity for arbitrary business writes.

## Review by commit

Each review compared the commit with its parent. The final review also compared the combined changes with `bbff5cb`. Checks covered handler order, cancellation, retries, lifetime and disposal, transaction boundaries, contention, duplicate recovery, diagnostics, tests, documentation and release dependencies. Follow-up changes are attributed to the commit containing the fix.

| # | Revision | Review and verification |
|---|---|---|
| 1 | `eff57ca` | Checked persisted identity against fixed SHA-256 vectors for Direct, empty producer and Unicode inputs. All three cases passed. Recorded the original graph, a Release baseline of 696 component tests and Direct measurements before changing dispatch. |
| 2 | `ed2aa21` | Reproduced self-wait and cancellation failures. Checked ancestor lookup, acquisition, disposal, decoding and saga save. Six failing cases plus a control passed after the fixes. Reviewed wrapper identity again in 6 and 12. |
| 3 | `4c0884c` | Reproduced delayed provider resolution inheriting a later source. Verified early and delayed resolution, additive routes, naming and retries. Replaced transport friend access with public handler checks. All 708 component cases passed. Transport-specific mutable settings received a further check in 11. |
| 4 | `154355d` | Checked route validation before capture, injected and context routers, suppression on nested dispatch and independent work, parent restoration and escaped scopes. Replay is limited to registered routes. Verified capture tests and 708 component cases. See 11 for stored generic types. |
| 5 | `720db7e` | Checked delivery identity across retries and new dispatches, recovery registration order, producer separation, replacement protection, matching prefixes, IDs and correlation. Rechecked identity vectors and all 140 saga component cases after adapting the prefix fixture. |
| 6 | `353df18` | Checked policy overlap, deferred activation, single invocation, explicit outcomes, cache eligibility and body reuse. Verified read-before-reservation and a concurrent winner with unreadable input. Added wrapper, independent-command and escaped-attempt coverage. The first full run passed 901 cases. Review additions brought component coverage to 716. |
| 7 | `cbc4047` | Checked project and package graph failures, linked inputs, version edges, missing test results and enabled-suite detection. Corrected Azurite readiness matching. All 17 Python checks passed against the original 19-package, 13-component layout. Reviewed the existing release workflow and shared MSBuild defaults. They already consume the new declarations. |
| 8 | `2ac1053` | Checked disjoint selection, session access, mapping-only contributions, registration validation and borrowed versus factory-owned stores. Verified custom providers, MongoDB registration and driver-free in-memory consumers. All 719 component cases passed. |
| 9 | `407ae67` | Reviewed SQL Server lock identity, quoted names, explicit row counts, failed opens, rollback, initialization and outbox progress. Verified 727 component and 190 integration cases. The follow-up in 12 replaces the original missing-index behavior. |
| 10 | `f2a6726` | Reviewed PostgreSQL-specific SQL, ownership and naming. Mixed events and decorated commands exercised the shared serializer pool at `MaxPoolSize=1`, including commits during decoding. Full suite passed 929 cases. Verified all 25 package identities with the new providers. |
| 11 | `98005e9` | Checked saga conditional writes under `NOCOUNT`, quoted SQL identifiers, ETags, MongoDB acknowledgement and purge races, configuration snapshots, conflicting overrides and old generic assembly versions. Verified all 1,000 cases and 23 enabled integration suites. Review found early validation of saga defaults, fixed in 12. |
| 12 | Final commit | Merged saga settings before validation, forwarded policy and delivery cancellation to callbacks, and distinguished unrelated stores during nested reservation. Two new SQL Server alias cases failed before comparing the shared lock resource and passed afterwards. Removed broker callback allocations and a repeated body await. Checked store registration, examples, demos, architecture rules and external consumer builds. The approved follow-up also repairs missing SQL Server indexes, unifies reservation checks, narrows saga recovery candidates and strengthens CI verification. |

## Verification

Use the [verification commands](architectural-refactoring.md#verification-commands-after-approval) with the [documented test settings](../../README.md#running-the-tests). The component run excludes integration cases. The full run includes them.

| Check | Result |
|---|---|
| Release build | Zero warnings and zero errors. Library and test targets remain unchanged. |
| Component tests | 803 passed across seven projects with no failures or skips. |
| Full Release tests | 1,037 passed including 234 integration cases. Zero failures and zero skips. The TRX verifier confirmed all 28 required suites. |
| Infrastructure | Temporary SQL Server 2022, PostgreSQL 17, MongoDB 7 replica set, RabbitMQ 4.4 and Azurite 3.37. The existing local Service Bus simulator was used. No live Azure service was tested. |
| Formatting | Exit code 0. No changes across 626 files. The SDK reported project references without matching metadata while loading the workspace, also observed at baseline. |
| Release and architecture | 23 Python tests passed. `build/release.py check` found 25 packages in 17 components. `build/smoke_packages.py` checked the packages and compiled 14 isolated consumers, including public policy, recovery, store and session extensions. |
| Documentation | Checked relative file references and local section anchors across 53 Markdown files. All 11 JSON examples parsed. |
| Workflows | Local actionlint 1.7.9 checks passed for component, integration and release workflows with shellcheck and pyflakes disabled. GitHub-hosted workflows and publishing were outside the local run. |

**Persistence across development builds.** Twelve process-level checks exercised the same stored records in both directions across `bbff5cb → 98005e9 → bbff5cb`. SQL Server, PostgreSQL and MongoDB preserved duplicate suppression, purge, empty and pending outbox batches and progress. Those three providers and Azurite preserved active and terminal saga records, pending identity, ownership, metadata, lookup and conditional cleanup. The final changes leave these persisted representations intact.

**Demos.** Local HTTP exercises covered Direct cancellation, cooking, serving and review, RabbitMQ duplicate replay and both consumers, Service Bus fluent and configuration registration, scheduled withdrawal and delivery, and mixed transport queries and saga completion in both arrival orders. The opt-in [Direct PostgreSQL demo](../../demo/direct/README.md) returned counts of 1, 1, 2 and 2 including a restart. The default demo has no PostgreSQL requirement.

## Performance observations

The Direct probe used .NET 10.0.16 Release with tiering disabled, 8,000 warm-ups and the median of three 20,000-operation batches. Times are indicative on this machine. Allocations are bytes per synchronous completion.

| Direct operation | Original ns | Revised ns | Original bytes | Revised bytes |
|---|---:|---:|---:|---:|
| Command | 626 | 431 | 1,120 | 984 |
| Query | 524 | 419 | 864 | 832 |
| Empty event | 536 | 427 | 936 | 816 |
| Two subscribers | 795 | 568 | 1,224 | 1,048 |

A separate probe compared `bbff5cb` with the revised broker code using prebuilt envelopes and in-memory Inbox and Sagas. Six interleaved processes per version each ran a warm-up and five timed batches. Values show baseline → revised medians. In the final column, calls count deserializations, read-only receipt lookups and atomic reservations per delivery. They matched in both versions.

| Operation | µs per call | Thousand calls/s | Bytes per call | Calls |
|---|---:|---:|---:|---|
| Unselected Direct event | 0.885 → 0.682 | 1,129 → 1,466 | 1,192 → 1,024 | No store factory |
| Broker cache hit | 1.933 → 1.656 | 517 → 604 | 1,120 → 1,096 | Only one cache read |
| Ordinary fresh event | 5.675 → 5.622 | 176 → 178 | 4,168 → 4,000 | 1 / 0 / 1 |
| Ordinary duplicate | 4.527 → 4.189 | 221 → 239 | 3,696 → 3,632 | 1 / 0 / 1 |
| Mixed fresh event | 7.953 → 7.794 | 126 → 128 | 5,600 → 5,592 | 1 / 1 / 1 |
| Mixed duplicate | 4.165 → 3.856 | 240 → 259 | 3,760 → 3,496 | 0 / 1 / 0 |
| One immediate retry | 24.166 → 24.815 | 41.4 → 40.3 | 12,841 → 12,633 | 1 / 0 / 2 |

The first run exposed extra allocations on cache hits and retries. The final run followed the removal of the two broker delegates, unnecessary content-type splitting on exact matches and the second payload await. The retry latency increase of 2.7% was within measured variation across processes. The probe observed one ordinary transient activation per attempt and none on cache hits.

**Pending saga lookup.** At `98005e9` the probe alternated hits and misses under one saga name with roughly 781 bytes per record, three candidates without receipt metadata and 256 unrelated controls. After three warm-ups, 15 timed calls per case returned exactly the matching candidates and those without receipt metadata. With 100 then 1,200 pending records, median hit/miss times rose from 0.775/0.771 to 2.360/2.394 ms on PostgreSQL and 9.149/9.806 to 46.097/43.256 ms on Azurite. These are warm local candidate lookups. Reloads and sends are excluded.

## Follow-up review

A second review covered all 12 changes against `bbff5cb`, including the uncommitted corrections before amending the final commit. The three original findings were reproduced at `19aefd1`. The corrections are part of the final commit. No new blocking finding remains.

### Nested deliveries

Previously, two PostgreSQL databases using the same table and delivery identity could reject independent work. A shared table accessed through different features could block until cancellation. [Reservation checks](../../src/Late4dTrain.Route66.Core/Execution/DeliveryReservation.cs) now compare a shared resource across features and a database location. Configured connections use server and database settings independent of credentials. Factories and aliases can supply a [stable domain](../../README.md#nested-deliveries-and-reservations). Unknown locations still conflict on the same resource unless both sides have explicit labels.

- [Six PostgreSQL regressions](../../src/Late4dTrain.Route66.Inbox.Tests/PostgreSqlNestedDeliveryTests.cs) cover the four combinations of Inbox and Outbox on a shared resource and two separate session namespaces. Four failed before the change. The shared cases now reject before opening another connection, roll back enlisted writes and permit a fresh child ID on retry. A two-server test confirmed automatic detection using explicit connections.
- [MongoDB](../../src/Late4dTrain.Route66.Inbox.Tests/MongoDbInboxTests.cs) verifies cross-feature reentry, rollback and later commitment on a replica set. [Component tests](../../src/Late4dTrain.Route66.Inbox.Tests/ReservationDomainTests.cs) check opaque factories, aliases, application names, clusters, databases and table names. Use separate tables and collections for normal deployments.

### Saga recovery

- [PostgreSQL](../../src/Late4dTrain.Route66.Sagas.PostgreSql/PostgreSqlSagaStateStore.cs#L138) reads the first envelope's receipt from JSONB. [Azure Tables](../../src/Late4dTrain.Route66.Sagas.AzureTableStorage/AzureTableSagaStateStore.cs#L126) projects the row key and pending JSON into a typed result and checks the first envelope locally. Both retain batches with missing or null receipts. The text filters also preserve escaped digests on SQL Server, MongoDB, Azure Tables and in memory. The runtime still checks ownership and the contiguous matching prefix before dispatch.
- Seven of 19 targeted cases failed before the changes. All 19 passed afterwards, including [1,002 Azure entities across pages](../../src/Late4dTrain.Route66.Sagas.Tests/Fixtures/AzurePendingPagesFixture.cs), terminal records, escaped JSON and receipts appearing only in payloads or later entries.
- On two local runs with 1,200 pending records, PostgreSQL median lookup time for a hit fell from 3.03–3.21 ms to 1.11–1.34 ms. Azurite scan times varied in both directions. Measured allocation fell by about 7%. With 600 additional records containing the target receipt only in the payload, both providers returned four candidates for reload instead of 602.
- Azure must still read the pending JSON in the matching partition. [Matching candidates and records without receipt metadata](../../src/Late4dTrain.Route66.Sagas/SagaMessageRecovery.cs#L41) are reloaded sequentially. These local measurements exclude production network latency. No new index or storage format was introduced for saga data.

### SQL Server Outbox

[Initialization](../../src/Late4dTrain.Route66.Outbox.SqlServer/SqlServerOutboxStore.cs#L75) checks both filtered indexes independently under the schema lock. [Regression tests](../../src/Late4dTrain.Route66.Inbox.Tests/SqlServerReceiptTests.cs) verify all four combinations of missing and retained indexes, quoted names, concurrent initialization and pending and completed receipts. Three cases failed against the old script. All six SQL Server receipt tests passed after the fix. An isolated custom-schema check preserved an existing customized index when restoring its missing peer.

The user approved this provisioning change. Use the [provisioning instructions](../../src/Late4dTrain.Route66.Outbox.SqlServer/README.md#provisioning-and-recovery) to provision before startup on restricted accounts or large tables. The script leaves existing named indexes in place, including customized definitions.

### Verification and CI

One initial combined run timed out awaiting RabbitMQ readiness. The temporary harness switched to the broker's startup signal. A later PostgreSQL socket abort was reproducible while the runner changed threads between BDDfy steps and cleanup. The three affected PostgreSQL fixtures now run on the thread pool. Ten consecutive reruns of twelve PostgreSQL tests passed without retries inside the tests. The full Release run was repeated after this correction.

The [result verifier](../../build/verify_azure_test_results.py) now covers the nested PostgreSQL cases, RabbitMQ setup, logging and broker telemetry, and the MongoDB saga index query. In mixed classes it requires the integration method itself, so passing component tests cannot hide a missing or skipped infrastructure test.
