# Route66 architectural review and implementation plan

**Approved 17 December 2026 · One branch, 12 reviewed commits, one intended PR**

[Findings](#findings-that-drive-the-first-tests) · [Execution design](#proposed-execution-architecture) · [Packages](#proposed-projects-and-dependencies) · [Registration](#public-registration-and-configuration) · [Persistence](#persistence-decisions) · [Tests](#regression-and-verification-strategy) · [Commit sequence](#implementation-checklist-and-suggested-pull-requests) · [Acceptance](#acceptance-criteria) · [Implementation and commit reviews](architectural-refactoring-review.md)

Review baseline [main at 2aa691f, PR #43](https://github.com/late4dtrain/route66/commit/2aa691f5262e42ff4d6bbf60f708492ae9d0680c). After the pull, `HEAD`, `main`, `origin/main` and `FETCH_HEAD` agreed. The tree matched the final feature branch for the fixes squash-merged in PR #43. The worktree was clean. GitHub authentication prevented a separate live reference check. The branch starts at that revision. Route66 has not had a public release. The baseline below is the source tree before the refactoring. The public setup instructions describe the initial API. See the [review record](architectural-refactoring-review.md) for the implemented choices, verification results and remaining limits.

## Recommendation

Keep a small, fixed execution order in Core. Let one selected policy own the transaction around a **whole handler group**, let any number of ordered participants recover earlier work from delivery identity, and let an optional capture intercept immediate sends and publishes. These three decisions are independent. When a receipt already exists, ordinary work has finished, yet pending saga messages can still require delivery.

Move registrations, configuration binding and hosted services into the feature DI packages. Extract four SQL providers and keep memory stores in their features. Adopt one explicit store per feature, provider-owned settings and one ownership convention. Keep current data readable and writable. Defer ordinary Azure Tables providers.

Start with reproducible regressions, then isolate outgoing capture before replacing the receipt paths. Split packaging from execution changes. Keep every commit buildable and include the first-use guidance, tests and review evidence in the single PR.

### Objectives and limits

- Preserve Direct, Azure Service Bus, RabbitMQ, commands, events, queries, CloudEvents, correlation, scheduling, cancellation, retries with backoff and jitter, duplicate detection, durable writes, recovery, diagnostics and independent releases.
- Remove Core and shared DI knowledge of Inbox, Outbox and Sagas. A new policy, recovery participant or persistence provider must compile outside the repository without friend access or a change to the dispatch algorithm.
- Define the initial public API and package structure. Update the in-repository demos and tests alongside the implementation. Keep the library target `netstandard2.1`, C# 10 and test target `net10.0`. Preserve handler and routing ergonomics where they work.
- Only writes explicitly enlisted in the selected store are atomic with its receipt. A saga saves independently. Sending after commit remains at least once. A handler calling an external system or another database does not acquire a distributed transaction.
- **No schema, persisted format, identity algorithm, wire format or scheduling changes are proposed.** Treat any subsequently required storage change as a separate decision before implementation. See [Storage compatibility](#storage-compatibility).

### Evidence and baseline checks

The review covered [AGENTS.md](../../AGENTS.md), the [root guide](../../README.md), the component, provider, test, demo and deployment guides (44 tracked READMEs in total), implementation and regression fixtures, [the solution](../../src/Route66.slnx), build metadata, Python scripts and workflows. Paths below are relative to `src/Late4dTrain.Route66.` unless qualified. Line references are for `2aa691f`.

| Prior decision | Constraint carried into this plan |
|---|---|
| [Unified handler registration](../unified-handler-registration.md) | Shared handler collection, closed contracts, existing lifetimes, explicit receive binding, deferred validation and no temporary service provider. |
| [Explicit Direct dispatch](../explicit-direct-dispatch-registration.md) | This supersedes the earlier Direct syntax. Only `Receive` attaches handlers. Immediate and scheduled operations share routes. A broker receive is incoming-only. |
| [Saga lifecycle](../saga-lifecycle-handler-interfaces.md) | Preserve four roles, conditional outcomes, separate finish/cancel indicators, versioned deletion and null state with pending sends. |
| [Terraform and CI](../terraform-local-and-ci.md) | Preserve isolated state, trusted Azure jobs, result verification, independent cleanup and the Azure-disabled Azurite route. |

| Check on unmodified code | Result |
|---|---|
| Release build, SDK 10.0.405 | Passed with 0 warnings and 0 errors after rerunning outside the sandbox. The first sandboxed build exited 1 without a compiler diagnostic. |
| Release `Category!=Integration` | **696 passed, 0 failed, 0 skipped**. Core 141, Direct 81, Service Bus 105, RabbitMQ 71, Inbox 112, Outbox 46, Sagas 140. |
| Formatting with no restore | Exit 0. The first run reported workspace-loading warnings. A diagnostic repeat reported 0 of 555 files formatted and no matching warning detail. Recheck on each branch. |
| Python unittest discovery | 3 passed. All three exercise the Azure result checker. There are no tests of `release.py` in this revision. |
| Isolated diagnostic probes | Five observations below reproduced using the built libraries and in-memory services on .NET 10.0.16. Temporary probe code was removed. These checks are separate from the 696 tests. |
| Full integration baseline | Deferred to the approved work. The reported 187 integration cases and 883 combined passes are historical figures. Recount executed, failed and skipped cases from fresh results. |

## Current architecture

Arrows point from a project to its dependency. The diagram groups equivalent edges. DI denotes `Extensions.Microsoft.DependencyInjection`. The solution has 19 libraries in 13 release components, seven test projects and eleven demo projects.

```mermaid
flowchart TD
    TDI["Direct / AzureServiceBus / RabbitMq DI"] --> T["Corresponding transport"]
    TDI --> D["Shared DI"]
    T --> C["Core"]
    B["AzureServiceBus and RabbitMq"] --> J["Serialization.SystemTextJson"]
    J --> C
    D --> C
    IP["Inbox.MongoDb"] --> I["Inbox + DI + both SQL dialects"]
    OP["Outbox.MongoDb"] --> O["Outbox + DI + both SQL dialects"]
    I --> D
    O --> D
    SP["Four saga providers"] --> SD["Sagas DI"]
    SD --> S["Sagas"]
    SD --> D
    S --> C
    C -. internal feature hooks .-> X["Inbox / Outbox / Sagas"]
    D -. selection by feature combinations .-> X
```

The dotted edges represent knowledge in code. Core has no project reference to the optional features. It does depend on Microsoft DI abstractions for scopes, diagnostics and logging abstractions, and time support. Retain the existing scope factory for this refactor. Replacing every container abstraction would expand the public surface without solving receipt ordering.

### Where the boundaries leak

| Area and evidence | Consequence |
|---|---|
| [HandlerRunner](https://github.com/late4dtrain/route66/blob/2aa691f5262e42ff4d6bbf60f708492ae9d0680c/src/Late4dTrain.Route66.Core/Handling/HandlerRunner.cs#L34) lines 34–48, 69–237, 253–329 | A singleton lazily discovers selection, sometimes via a temporary scope. It resolves handlers, distinguishes adapter shapes, probes stores, delays materialization, wraps execution, infers success from `invoked` and runs saga recovery alongside telemetry, retry and disposal. The ordinary command and event paths duplicate decisions. |
| [ReceiptSelection](https://github.com/late4dtrain/route66/blob/2aa691f5262e42ff4d6bbf60f708492ae9d0680c/src/Late4dTrain.Route66.Core/Handling/ReceiptSelection.cs#L5) lines 5–28, `Core/Handling/IHandlerInbox.cs` lines 7–10, `IHandlerOutbox.cs` lines 9–53, `Core/Receiving/ICommittedReceiptLookup.cs` | Two equivalent execution callbacks coexist with a marker, lookup, fallback probe, recovery contract, batch and ambient static scope. A new feature would require coordinated edits across several packages. |
| [HandlerReceipts](https://github.com/late4dtrain/route66/blob/2aa691f5262e42ff4d6bbf60f708492ae9d0680c/src/Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/HandlerReceipts.cs#L24) lines 24–85 and `Route66Builder.cs` lines 159–205 | Shared DI interprets a Boolean, discovers saga recovery descriptors and emits a five-way enum. `None` also covers an enrolled ordinary Outbox contract. The actual selection then happens inside `HandlerOutbox`. Removing this indirection must preserve lazy store resolution and overlap checks. |
| [ReceivedMessageProcessor](https://github.com/late4dtrain/route66/blob/2aa691f5262e42ff4d6bbf60f708492ae9d0680c/src/Late4dTrain.Route66.Core/Receiving/ReceivedMessageProcessor.cs#L74) lines 74–134 | Broker processing and the runner both consult selection. The cache read mutates closure state and the presence of a task controls the eventual write. A naive generic cache decorator can skip recovery, record failures as successes, or suppress a valid delivery after a subscriber change. |
| [Router](https://github.com/late4dtrain/route66/blob/2aa691f5262e42ff4d6bbf60f708492ae9d0680c/src/Late4dTrain.Route66.Core/Routing/Route66Router.cs#L31) lines 28–41, 66–76, `Outbox/OutgoingBatch.cs` lines 21–75, `OutboxDispatcher.cs` lines 99–158 | Routing knows the batch, operation Boolean and ambient outbox. The dispatcher reaches into internal route lists. The existing route check before snapshot and allow-listed replay are valuable. |
| `Core/Messaging/MessageMetadata.cs` lines 24–53, `MessageScope.cs` lines 23–64, `Sagas/SagaRunner.cs` lines 52–71 and 143–155 | Public conversation data also transports hidden retry state and storage identity. Reconstructing these from a decorator's public context loses producer identity. A nested conversation can mask the ambient dispatch. |
| [SagaRegistration](https://github.com/late4dtrain/route66/blob/2aa691f5262e42ff4d6bbf60f708492ae9d0680c/src/Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/SagaRegistration.cs#L108) lines 108–129, `Sagas/SagaMessageRecovery.cs` lines 37–90, `Sagas/UnsentMessages.cs` lines 89–191, 216–241 | The separate recovery registration survives decorators. The algorithm checks ownership, reloads and sends only a matching prefix. Saga replay resolves stored CLR names using `Type.GetType`, whereas ordinary replay uses registered wire contracts. Merging these formats would strand work. |
| `Inbox/Route66InboxOptions.cs` lines 10–51 and `Outbox/Route66OutboxOptions.cs` lines 11–57 | Both know DI descriptors, store selection and SQL dialects. Both Mongo session proxies use internal handler types. An external provider cannot use the same integration surface. |
| `Sagas.Extensions.Microsoft.DependencyInjection/Route66SagaOptions.cs` lines 43–77 and `SagaRoute66BuilderExtensions.cs` lines 24–30, 58–76 | The last store replaces its predecessor while the first settings and worker registration can win. A provider allow-list in the shared saga configuration complicates external stores. Inbox and Outbox already reject multiple stores. |
| `Inbox/Relational` and `Outbox/Relational` store and SQL pairs | Both repeat open, schema transaction, reserve, parameter, row-count and disposal logic. A `postgres` flag chooses DDL, time, locks and parameter sizes. Saga SQL stores separately own drivers and versioned record operations. |
| `.github/scripts/release.py` lines 133–205, 224–230 | Regex project discovery and skipping unknown references allow graph errors. Verification checks versions of known dependencies that are present. A missing package edge can escape. Changes outside project directories are invisible to dependency freshness checks. |

### Findings that drive the first tests

Severity ranks possible consequences. The probes used public entry points, a forwarding store and deterministic cancellation. The temporary compiler reported assembly-unification warnings for Microsoft.Extensions 8 references against the 10 test dependencies. The solution build itself was clean. These results describe the original main branch before implementation.

| Priority and evidence | Observation and required response |
|---|---|
| **High · reproduced** · `Outbox/HandlerOutbox.cs:70–99`, `Outbox/InMemoryOutboxStore.cs:31–56`, `Core/Handling/HandlerRunner.cs:256` | An enrolled Direct command awaits an immediate Direct query. Its injected router sends under `MessageScope.BeginSendingAs` with the parent ID. The second reservation waited on the first until cancelled. Add bounded tests for both stores. Preserve ancestor reservations separately from capture, reject self-wait before lookup or reserve, and allow independent replicas to wait normally. Inbox already guards some paths in `HandlerInbox.cs:43–81,94–98`. Its historical lookup at lines 32–41 needs the same check. |
| **High · reproduced** · `Core/Receiving/ReceivedMessageProcessor.cs:137–157` | A serializer cancelled the delivery and threw `FormatException`. The processor returned a rejection. Null and incompatible results are also checked before cancellation. Give caller cancellation priority at this boundary. Verify no callback, cache write or permanent rejection, including on query paths. |
| **High · reproduced** · `Outbox/HandlerOutbox.cs:79–109` | A store cancelled after acquiring and returned its transaction. The command ran once before cancellation escaped. Recheck immediately after acquisition inside protected disposal and before every callback. Roll back and allow redelivery. Compare `Inbox/HandlerInbox.cs:107–116`. |
| **High · reproduced** · `Sagas/SagaRunner.cs:139–160`, `Sagas/InMemorySagaStateStore.cs:34–68` | A start handler cancelled the dispatch token and returned normally. The dispatch returned successfully and state was saved. Check before persisting and in cancellable store operations. Keep business `Cancel()` separate. Never infer rollback of a write already committed. |
| **High · reproduced** · `Extensions.Microsoft.DependencyInjection/Route66ServiceCollectionExtensions.cs:90–121`, `Route66RouteRegistry.cs:22–37,55–67` | Build provider A, change `Source` in another `AddRoute66` call, then resolve A's envelope factory for the first time. A sees the second source. This can change receipt ownership. Snapshot the registry per completed configuration, including policy, prefix and route factories. Test both early and delayed resolution. |
| **High · verify on SQL Server** · `Sagas.SqlServer/SqlServerSagaStateStore.cs:117–139,274–279` | A stale update/delete is detected only when `ExecuteNonQueryAsync` returns zero. [SqlClient documents suppressed counts](https://learn.microsoft.com/en-us/dotnet/api/microsoft.data.sqlclient.sqlcommand.executenonquery?view=sqlclient-dotnet-core-6.1) under `NOCOUNT`, including a possible −1. Test stale and successful writes on a controlled session. Use an explicit affected-row result if confirmed, as receipt stores already do. |
| **Medium · inspect with provider tests** · SQL saga `OpenAsync` methods at SQL Server lines 244–249 and PostgreSQL lines 189–194, `Outbox/Relational/RelationalOutboxSql.cs:40–56` | Failed opens lack explicit disposal. SQL Server Outbox creates indexes only inside the table-absent branch. Verify cleanup and partial provisioning. Report missing indexes separately before any repair DDL. |
| **Medium · verify under contention** · `Inbox.MongoDb/MongoDbInboxStore.cs:51–116`, `Outbox.MongoDb/MongoDbOutboxStore.cs:57–94,130–151` | Inbox bounds retries for receipt contention and majority visibility. Outbox can propagate the first unresolved conflict and its purge selects IDs differently. Exercise delayed visibility, unrelated duplicate keys, purge plus ID reuse and unknown commit outcomes. Preserve failures when ownership is uncertain. |

Treat the cancellation and provider isolation corrections as explicit changes to edge behaviour. Include a failing regression demonstration before each fix and a passing test in the same PR.

## Proposed execution architecture

### Decisions and alternatives

| Decision | Why |
|---|---|
| A fixed dispatcher with typed policy and recovery hooks | Per-handler decorators remain useful application code, but they cannot atomically wrap an event fan-out or safely recover unreadable messages. A freely reorderable middleware chain could move serialization inside a transaction, perform cache writes too soon or retry a committed send. Enforce the essential order once. |
| Zero or one transaction owner per incoming contract, zero or more recovery participants | Two independent receipt transactions can commit differently. Recovery must remain possible after an ordinary commit. New features contribute capabilities and do not extend an enum of feature combinations. |
| Keep envelope validation, serializer, cache, retries and transport settlement as distinct existing responsibilities | The serializer and cache already have replaceable interfaces. An extra middleware interface for each action would force allocations and spread invariants across packages. Retain the broker-specific receive loops and query reply logic. |
| Preserve the stock handler interfaces and scoped activation | Existing handlers, third-party decorators, manually constructed runners and shared transport registration stay straightforward. The execution extension API is for feature authors. |
| Neutral ambient capture with typed operations | A scoped router decorator alone misses an injected singleton router or a stored context. Wrapping every transport would repeat logic. A router-bound capture can intercept the two operations after route validation. |

### Proposed public extension surface

These are contract sketches for review. Put execution contracts in `Late4dTrain.Route66.Execution` in Core. Keep the coordinator, factories for constructing attempts, retry loop and memoization private.

```csharp
public enum ExecutionOutcome { Handled, Duplicate }
public enum ProbePurpose { BeforeMaterialization, PreviousOwnership }
public enum ProbeResult { Unknown, Committed }

public interface IHandlerExecutionPolicy
{
    ValueTask<ProbeResult> ProbeAsync(
        DeliveryInfo delivery, ProbePurpose purpose, CancellationToken token);

    Task<ExecutionOutcome> ExecuteAsync<T>(
        HandlerAttempt<T> attempt, CancellationToken token) where T : IMessage;
}

public interface IDuplicateRecovery<T> where T : IMessage
{
    Task RecoverAsync(DeliveryInfo delivery, CancellationToken token);
}

public interface IIndependentHandler { }

public interface IOutgoingMessageCapture
{
    void Send<T>(T message, CancellationToken token) where T : ICommand;
    void Publish<T>(T message, CancellationToken token) where T : IEvent;
}
```

- `DeliveryInfo` exposes the mapped contract, operation, origin, original metadata and stable delivery identity. Identity calculation is lazy. Separate immutable conversation fields from a neutral identity value with a producer-aware handled key, a stable storage key and consumer namespace helper. Keep the exact algorithms below. The delivered payload and a service locator are absent from recovery.
- `HandlerAttempt<T>` exposes `Delivery` and a single-use `InvokeAsync(CancellationToken)` for the whole ordered group. Only Core constructs it. The message is already available or its permanent read failure is saved. Invocation rethrows that failure before calling user code. The policy can reserve, bind a scoped session, invoke once, commit, release, then perform best-effort dispatch. It returns an explicit outcome. Guard double invocation, use after completion, and inconsistent results in contract tests. Never use callback execution as the signal for a duplicate.
- `Unknown` leaves the final decision to the reservation for ordinary handlers. For independent handlers it permits normal execution. Only a positive committed check or the atomic reservation can establish a duplicate. A thrown lookup error fails the attempt. For a committed duplicate the owner performs its own due work before returning, including any ordinary Outbox dispatch. Core then calls the ordered recovery participants. Propagate recovery failures through recoverability without replaying the ordinary work.
- `IIndependentHandler` describes a handler that commits its own work and isolates its sends. A visible adapter implements it. An ordinary decorator remains ordinary unless it explicitly takes responsibility for the same contract. Register recovery independently of the visible handler. Never unwrap decorators or infer their target from implementation names.
- Provide a read-only current execution accessor for adapters. It exposes original delivery identity and dispatch-local `GetOrCreateState<TState>(owner)` for retry state. Hold it separately from `MessageScope` conversation changes. Scope it to the active delivery, restore parents on exit, and keep the current message-ID check for replacement contexts. One state entry per saga definition spans local retries. A second dispatch with identical IDs gets new state.
- Shared DI supplies `AddExecutionPolicy<TPolicy>(selection, options)` and `AddDuplicateRecovery<TMessage,TRecovery>()` on `Route66Builder`. The former records a wildcard or a copied set of exact incoming contracts, ordinary broker-cache eligibility, and whether ordinary command construction can be deferred until invocation. The latter records an ordered recovery mapping independently of handler activation. Use one immutable plan per provider and operation/contract. Dispatch resolves the scoped policy by its selected type only. A manually built runner accepts the equivalent plan or an empty default.
- No-feature dispatch takes a direct route through the existing typed invoker. Use closed delegates cached once per contract for broker entry and reply types. Keep configuration and resolved services out of static caches. Do not scan registrations, reflect over decorators or build a provider on dispatch.

### Ordering, ownership and lifetime

```mermaid
sequenceDiagram
    participant B as Broker receiver
    participant C as Core dispatcher
    participant P as Selected policy
    participant H as Ordered handlers
    participant R as Recovery participants
    B->>C: Validated envelope and lazy body
    C->>C: Select plan and applicable cache path
    loop Fresh attempt scope until success or retry budget ends
        C->>C: Resolve actual group when required
        C->>P: Probe identity when eligible
        P-->>C: Committed or unknown, resources released
        alt Already committed
            C->>R: Recover by identity in registration order
        else Unproven mixed delivery
            C->>C: Read once outside transaction, retain permanent error
            C->>P: Execute prepared attempt
            P->>P: Atomically reserve
            alt Concurrent winner
                P-->>C: Duplicate after due ordinary work
                C->>R: Recover by identity
            else Reservation acquired
                P->>H: Invoke once or surface saved read error
                H-->>P: Success, failure or cancellation
                P->>P: Commit or roll back, then dispose
                P-->>C: Post-commit dispatch and handled, or throw
            end
        end
        C->>C: Dispose scope before any backoff
    end
    C-->>B: Final result or exception for settlement
```

The diagram shows the difficult mixed broker case. The following order also covers the simpler paths.

1. **Ingress.** A broker validates the mapped wire type and media type before any skip. Construct delivery identity from the envelope, never from the deserialized runtime type. Direct supplies a typed value, operation and metadata and bypasses broker serialization and caching. Preserve command-first dynamic dispatch where applicable. A Direct publish of a dual-role type must use event semantics.
2. **Choose the plan once.** Look up the mapped operation and contract, cache policy and independent recovery mappings. Keep one lazy body result and at most one cache read per broker delivery. If no deferred classification is needed, perform eligible cache lookup and validate the body before activation as today. Carry explicit cache eligibility and hit/miss state through completion.
3. **Start one attempt.** Clear inherited capture, open a fresh async DI scope, bind original execution, log scope, message scope and handler span. Resolve a command once or enumerate the actual event services once. Share the event context and scoped dependencies. Fast-path a plain selected Inbox command with a lazy activator, so a duplicate or initialization failure constructs no handler. A command with a recovery mapping must inspect the visible handler. Never freeze event subscribers from descriptor counts. Respect late changes, open generics, factories and explicit `IEnumerable`.
4. **Classify using independent facts.** Does the group contain handlers, does any visible handler need the ordinary boundary, and is metadata-only recovery registered? An empty event still validates fresh input. A selected independent-only group can check cache or previous ownership without reserving. Ordinary subscribers and independent adapters run in their original order, including when interleaved.
5. **Probe and prepare.** For selected mixed or decorated broker deliveries, check for commit using identity alone. Close the reader, connection or fallback reservation before serialization. On a miss deserialize once, outside the transaction, and validate assignability. If decoding failed permanently, retain the error for the reservation decision. Cancellation takes precedence. A failed store lookup must never look like absence.
6. **Reserve and execute.** The final atomic reservation decides even after a negative probe. If another replica committed during the read, recover the winner's pending work even when the body is unreadable. On acquisition recheck cancellation. Surface a saved read error inside the protected boundary so rollback frees the ID. Otherwise expose the session, invoke in order, stop at the first failure, close capture, recheck cancellation and commit. Roll back uncommitted work and release the transaction on every path. No ordinary transaction includes saga persistence.
7. **After the decision.** Dispatch an ordinary committed batch only after releasing connections. Failed ordinary sends remain pending for the worker. For a duplicate, recover matching independent sends after any due ordinary batch. A failed independent recovery leaves the receipt committed. Never apply a lifecycle transition to retry a saved send.
8. **Retry and settle.** Dispose the attempt before delay. Preserve original errors if cleanup also fails. A disposal failure after success must not start a new local handler attempt. Reuse the same object, IDs and dispatch state. Recreate handlers according to their lifetimes and create new transactions. Preserve predicates, jitter, `TimeProvider`, permanent failure and exhaustion semantics. Remember eligible cache misses only after success. Local retries stay inside the same broker delivery. Send a query reply before settlement, keep rejected replies best effort, and preserve each transport's existing acknowledgement, rejection and redelivery rules.

### Behaviour that must survive the new boundaries

The rows are test cases. They should never become a combined feature enum.

| Delivery | Broker cache | Receipt and recovery |
|---|---|---|
| Query | Bypass | Never probe, reserve or capture. Always run and answer again. Preserve handler retry and failure reply behaviour. |
| No selected policy | Existing early check | No policy or store resolution. An early hit completes without invoking handlers. Preserve this path even with unselected saga mappings. |
| Ordinary Inbox without recovery mappings | Bypass | Validate broker input first. Reserve before constructing a plain command. Inspect subscribers before reserving events. |
| Ordinary Outbox without recovery mappings | Existing early check | A miss validates the body before atomic reservation. A committed receipt can trigger due dispatch. A cache hit leaves outstanding work to the worker. |
| Selected mixed event or decorated independent handler | Bypass, including stale hits | Probe on broker ingress, prepare outside the transaction, reserve atomically. Direct already has a value. Committed duplicates only run due dispatch and recovery. |
| Selected independent handlers only | Check after classification | On hit recover without reading. On miss or no cache, check historical committed ownership, including Direct, before a step. Never reserve. Preserve caching after a successful eligible miss. |
| No event subscribers | Retain applicable existing early check | Validate any required body, run no subscriber and create no receipt. |

Built-ins support a read-only committed check. For a custom store with only atomic reservation, a mixed probe may briefly reserve and dispose uncommitted work, then perform the real reservation after reading. Historical checks never use that fallback. Document that subscriber-removal protection requires a read-only lookup. A cache outage fails open with diagnostics. A durable-store outage fails the attempt. Preserve existing skip reasons and counts.


### Outgoing capture and saga recovery

- `Route66Router` validates the command or event route first. With no capture for this router, call the transport. Otherwise pass the original generic contract to the typed capture. Leave query, schedule and scheduled-cancellation methods unchanged. A missing route must fail before a message is buffered.
- Provide `OutgoingCaptureScope.Enter(router, capture)` and `Suppress()` with strict nesting and restoration in `finally`. Match router identity by reference. Scope flows via `AsyncLocal` across awaits, through both handler contexts and injected singleton routers. Every nested dispatch starts independent of its caller's capture, including inline queries. It can own another capture. Restore the parent on every exit, including exceptions and cancellation.
- Snapshot the operation, contract, payload, original ID, correlation and causation at send time. Preserve synchronized close and rejection of work escaping a closed batch. Release references to payloads when closing a shared ambient holder. A delayed Direct timer can otherwise retain the full batch via execution context (`Direct/DirectScheduler.cs:46–55,99–135`). Keep a lightweight closed marker for escaped work and preserve scheduled trace and conversation context.
- Track active ancestor reservations independently of capture. Match logical store domain, application owner and receipt key across awaited nested calls. Reject reuse with `InvalidOperationException` before touching the store. Clear entries as the transaction ends, including in inherited execution contexts. Do not impose process-wide locks or reject another concurrent consumer. Include a different-key control and an unrelated-store control.
- Put suppression at the independent adapter entry, including the case where a decorator hides its marker. Keep surrounding decorator sends in the ordinary batch. Only saga context send/publish buffers into saga state. An injected router inside the saga retains its immediate behaviour. Run saved-message delivery and recovery outside ordinary capture. Never clear a saga batch because another transaction accepted a buffered send.
- Give replay code a read-only catalog of registered outgoing contracts by operation. Resolve ordinary wire names and existing saga CLR names against the corresponding registered type, with separate codecs. Handle missing, ambiguous and invalid entries explicitly, keep the batch pending and report the failure. Verify custom router construction and persisted names before changing saga resolution. Build typed sender delegates once per recognized route, bounded by the route set.
- Keep saga retries tied to the observed instance and definition. Preserve completed-step tracking across local retries, the five-attempt optimistic conflict loop, and independent resend cadence. A completed or cancelled record has null state while sends remain. Delete conditionally only after the last send. No receipt implies no new guarantee beyond the retained history.
- Recovery uses the registration-ordered `IDuplicateRecovery<T>` list. Use `ISagaPendingDeliveryQuery` when available. Otherwise inspect at most 100 candidates per mapping, scoped via `ISagaOutboxQuery` when possible. Leave overflow to the hosted resender. Reload each candidate, verify owner, exact mapping and input, then send only the contiguous matching prefix. Preserve reentrant tails and recheck versions. Never call handlers, decorators, key selectors or lifecycle logic on this path.
- A change in subscribers can remove the last ordinary handler. Keep the same source, store and selection for the redelivery window. Do not infer ownership from the current list or require readable payloads for committed recovery. A different producer reusing the ID remains distinct.

## Proposed projects and dependencies

Use prefix `Late4dTrain.Route66.` throughout. Each `.DI` below expands to `.Extensions.Microsoft.DependencyInjection`. This yields **25 packable projects in 17 components**. Retain the seven test projects and eleven demo projects. Add the six new libraries to [Route66.slnx](../../src/Route66.slnx) and update references with their first consumers.

```mermaid
flowchart TD
    D["Shared DI"] --> C["Core / Execution"]
    J["Serialization.SystemTextJson"] --> C
    T["Direct"] --> C
    B["AzureServiceBus / RabbitMq"] --> J
    B --> C
    TDIs["Transport DI packages"] --> D
    TDIs --> T
    TDIs --> B
    IP["Inbox.SqlServer / PostgreSql / MongoDb"] --> ID["Inbox DI"]
    OP["Outbox.SqlServer / PostgreSql / MongoDb"] --> OD["Outbox DI"]
    SP["Sagas.SqlServer / PostgreSql / MongoDb / AzureTableStorage"] --> SD["Sagas DI"]
    ID --> I["Inbox"]
    OD --> O["Outbox"]
    SD --> S["Sagas"]
    ID --> D
    OD --> D
    SD --> D
    I --> C
    O --> C
    S --> C
```

Each provider also uses its own feature's public store contracts. Show direct references in the project files where used. No sibling provider or sibling transport is pulled in by a group in the diagram.

| Release component | Projects | Responsibility |
|---|---|---|
| `core` | `Core`, `Extensions.Microsoft.DependencyInjection`, `Serialization.SystemTextJson` | Neutral execution and existing shared routing, registration and serializer packages. Keep the existing release group. |
| `direct`, `servicebus`, `rabbitmq` | `Direct`, `AzureServiceBus`, `RabbitMq` plus their respective DI packages | Own transport behaviour and setup. Broker projects keep their default serializer. |
| `sagas` | `Sagas`, `Sagas.DI` | Lifecycle, recovery, memory, store contracts, registration and hosting. |
| `sagas-sqlserver`, `sagas-postgresql`, `sagas-mongodb`, `sagas-azuretables` | `Sagas.SqlServer`, `Sagas.PostgreSql`, `Sagas.MongoDb`, `Sagas.AzureTableStorage` | Independent installed providers. |
| `inbox`, `outbox` | `Inbox` and new `Inbox.DI`, `Outbox` and new `Outbox.DI` | Base libraries own policies, sessions, stores, memory and manual cleanup or dispatch. Their DI packages own builders, binding, service lifetimes and hosted workers. |
| `inbox-sqlserver`, `inbox-postgresql`, `inbox-mongodb` | New `Inbox.SqlServer` and `Inbox.PostgreSql`, existing `Inbox.MongoDb` | Provider-specific drivers, options, store, schema, session and fluent registration. |
| `outbox-sqlserver`, `outbox-postgresql`, `outbox-mongodb` | New `Outbox.SqlServer` and `Outbox.PostgreSql`, existing `Outbox.MongoDb` | Same ownership plus claim, cursor, defer and cleanup semantics. |

**Trade-off.** Ship provider registration with each provider, following Sagas. A provider package brings the feature DI layer transitively. A standalone feature or custom-store consumer can reference just the base package. A separate DI package per database would avoid that transitive cost but double the provider surface. Revisit only with a concrete container-free provider requirement. No new abstractions package, common persistence runtime or feature-to-feature reference is needed.

### Friend assemblies and extension boundaries

The current 27 `InternalsVisibleTo` grants include 18 production grants and nine to tests.

- Replace Core's five production grants with neutral execution contracts, dispatch state, identity and a route catalog. Replace shared DI's six grants with public registration hooks, including command/query requirements and access to the validated handler contract. Keep the registry itself private.
- Remove the two Inbox/Outbox grants to MongoDB. Expose scoped, feature-specific session access to provider proxies and a supported registration hook. Remove the four Saga provider grants. Give providers a small documented saga storage helper for initial versions and conservative pending-candidate filtering where required. Never expose mutable saga history or the runner.
- Permit the existing Sagas to Sagas.DI friend only if it keeps lifecycle adapters private within one release component. Prefer a small runtime-owned mapping factory when practical. Apply the same test to any proposed new friend. There should be **zero cross-component production friends**. Keep remaining test grants justified and listed. Verify new extensions in an assembly without grants.


## Public registration and configuration

Keep `AddRoute66`, `UseInbox`, `UseOutbox`, `UseSagas`, `For<T>` and the saga mapping verbs. Use the existing namespace `Late4dTrain.Route66.DependencyInjection`. The example assumes registered handlers, routes, contracts and configuration. Credentials are supplied privately.

```csharp
services.AddRoute66(configuration.GetSection("Route66"), routes =>
{
    routes.Source = new Uri("urn:orders:processor");
    routes.UseInbox(inbox =>
    {
        inbox.For<AcceptOrder>();
        inbox.UseSqlServerStore(options => options.Schema = "dbo");
    });

    routes.UseOutbox(outbox =>
    {
        outbox.For<DispatchOrder>();
        outbox.UsePostgreSqlStore(ordersConnection, options =>
            options.TableName = "route66_outbox").EnsureCreated();
    });

    routes.UseSagas(sagas =>
    {
        sagas.UseMongoDbStore(database, options =>
            options.CollectionName = "route66_sagas");
        sagas.Add<OrderWorkflow, OrderState>()
             .Named("orders")
             .StartsWith<OrderAccepted>(message => message.OrderId);
    });
});
```

### One convention for store selection

- `UseInMemoryStore()` is available on each DI builder. Install `Late4dTrain.Route66.Inbox.Extensions.Microsoft.DependencyInjection` for an in-memory inbox or `Late4dTrain.Route66.Inbox.SqlServer` for the SQL Server implementation including registration. Apply the same rule to the other features and providers. Keep driver references in the provider packages.
- `UseSqlServerStore` and `UsePostgreSqlStore` support a connection string, a factory returning a fresh connection, or configuration with an optional options callback. Retain the useful `Func<DbConnection>` form for receipt stores. Validate driver compatibility where needed and use typed connection factories where the saga implementation requires driver types. A DI-aware factory can use singleton dependencies. Dispose each returned connection even on open, cancellation, duplicate or transaction-start failure. Never accept a shared mutable connection as a singleton.
- `UseMongoDbStore` supports a privately supplied connection string with database options, a caller-provided `IMongoDatabase`, or configured settings. Reuse one client per provider lifetime. A borrowed database never transfers client ownership. `UseAzureTableStorageStore` is limited to Sagas.
- `UseStore(instance)` is borrowed. `UseStore<TStore>()` and `UseStore(sp => new Store(...))` produce one DI-owned singleton per provider. Validate a null factory immediately and a null result upon first resolution. Avoid multiple disposable aliases of a single object. A scoped proxy can be constructed before reservation and accessed only inside its active transaction. Respect synchronous and asynchronous disposal and host shutdown.
- Offer feature-specific `StoreBuilder` results with idempotent `EnsureCreated()`. Default automatic creation is off. Preserve lazy, synchronized, retryable first-use or maintenance initialization for receipts, and pre-receiver startup creation for Sagas. Retain manual initialization, cleanup, draining and saga schema creation for applications without a host. Report unsupported creation for custom stores explicitly.
- Exactly one store per enabled feature per service collection. Reject repeated Inbox or Outbox configuration, missing stores, duplicate selections, wildcard conflicts and overlapping explicit contracts across calls in either order. Omitted `For` covers all ordinary commands and events. Queries never enroll. Continue allowing separate saga mapping contributions to share one store, reject conflicting settings and repeated store selection. Maintain validation of saga names, roles, starts and handler counts.
- Snapshot completed settings and registry data for each provider. Preserve `WhenRegisteringHandlers` → `WhenConfigured` including appended work → registration checks and cumulative handler validation → freeze policy and route descriptors. Test nested and additive `AddRoute66` calls and mutation after provider creation. Never build a temporary provider, instantiate handlers, contact a store or open a connection to validate configuration.

### Binding and initial setup

Feature-level settings stay in `Route66:Inbox`, `Route66:Outbox` and `Route66:Sagas`. Bind one `Store` child per feature, with the chosen provider in code. The parameterless or options-only durable overload reads that subsection. Explicit connection strings, databases or factories select code-based provider settings. Apply defaults, then bound values when selected, then callback overrides. Validate final options and report paths without values. Reject unknown settings within enabled sections, ambiguous inputs and invalid timers, batch sizes or identifiers. Keep configuration read-once and code-only handlers, filters, serializers and factories.

```json
{
  "Route66": {
    "Inbox": {
      "Retention": "7.00:00:00",
      "Store": {
        "Schema": "dbo",
        "TableName": "route66_inbox",
        "EnsureCreated": false
      }
    }
  }
}
```

For this example inject `Route66__Inbox__Store__ConnectionString` privately. A section alone never activates a feature. A provider binds its own supported keys via the selected builder's `StoreConfiguration`. Avoid a central list of providers. Use `Schema` and `TableName` for SQL, `DatabaseName` and `CollectionName` for MongoDB, and `TableName` for Tables. Validate and quote names per dialect, including length limits for derived index and lock names. Preserve the default resource names and locks. An opt-in custom name targets another resource and performs no automatic data move.

| Application need | Initial configuration |
|---|---|
| In-memory or custom storage | Reference the feature's DI project and select the store inside its registration callback. |
| Durable receipts or saga state | Reference one provider per feature. Select `UseSqlServerStore`, `UsePostgreSqlStore` or `UseMongoDbStore` and configure the target database and object names. |
| Saga state in Azure Tables | Use `UseAzureTableStorageStore` and configure the `Sagas:Store` section. |
| Automatic schema creation | Set `Store:EnsureCreated` or chain `.EnsureCreated()`. A bare service provider needs explicit saga schema initialization. |
| Custom receipt provider | Expose `IInboxReceiptLookup` or `IOutboxReceiptLookup` when supported. Forward read-only lookup through decorators and register session proxies through the public builder. |

### Third-party providers

Keep `IInboxStore`, `IOutboxStore`, `ISagaStateStore` and their distinct transaction and query contracts. Preserve the current reservation return convention at the store boundary, where a null transaction means a proven commit. Convert it immediately into the policy outcome. A lookup returns only committed rows, including undelivered Outbox batches, never extends retention and never acquires a lasting reservation. A provider must surface failure or uncertainty as an error.

Retain the ADO.NET `IInboxSession` and `IOutboxSession` contracts without adding a driver to the base library. Expose a scoped `IInboxSessionAccessor` or `IOutboxSessionAccessor` with `GetRequired<TSession>()` and a DI builder method to register a scoped proxy. A custom transaction implements its provider-specific session interface. The proxy resolves that interface at property access, shares the current transaction and throws outside its active lifetime. The transaction owns commit and disposal. MongoDB is the first consumer. Prove usability by compiling a separate custom provider, decorator and policy against packed public contracts.


## Persistence decisions

Extract SQL by provider. Keep reservation and lease algorithms inside the relevant feature's provider. Share only the repeated internal ADO.NET mechanics through linked source under `src/Shared/Relational/`, explicitly included by the consuming projects. Start with cancellation-safe open and disposal, parameter creation, a schema transaction helper and ownership transfer on successful reservation. Add a helper only where multiple providers exercise the same contract. Use per-feature shared source for identical session plumbing if needed. Test helpers through each provider.

This avoids a new transitive package and keeps drivers out of the runtime. The cost is that changes to linked source must mark **every consuming component** as changed. Implement and test release tracking before the first shared file is linked. A general repository layer, a Boolean dialect selector and a common SQL/Mongo transaction abstraction would hide differences in ownership and concurrency.

| Provider | Invariants and verification |
|---|---|
| SQL Server | Keep `Microsoft.Data.SqlClient` with the provider. Preserve transaction-owned schema and per-receipt application locks, binary receipt key collation, committed visibility, server UTC timestamps, `READPAST`/update-lock claim and purge, conditional lease and cursor updates, explicit `@@ROWCOUNT` and `nvarchar(max)` for large batches. Cover `NOCOUNT`, concurrent initialization, exact name comparison and stale saga writes. Check case and trailing-space semantics against existing collation before proposing any change. |
| PostgreSQL | Keep `Npgsql` with the provider. Preserve advisory schema locks, `ON CONFLICT DO NOTHING`, read-committed reservation, server statement time, `FOR UPDATE SKIP LOCKED`, conditional updates and `RETURNING`. Preserve ordinary text batches and saga `jsonb` lookup despite property reordering. Test a single-connection serializer and long/quoted identifiers. |
| MongoDB | Keep single-document saga writes distinct from transactional receipt stores. Require transaction-capable deployments for the latter, primary snapshot reads, majority commit confirmation and the same client session for business writes. Resolve uncertain commits on the same session and verify the exact reservation. Never replay user code to check a commit. Test bounded contention, partial indexes, clock and retention, lost leases and unrelated business uniqueness errors. |
| Memory | Deterministic component reference for reservations, rollback, duplicate blocking, lease takeover, cancellation and cleanup. Keep it driver-free. No restart durability or database enlistment. Preserve version uniqueness across saga deletion and recreation. |
| Azure Table Storage | Keep the saga provider's escaped partition and row keys, ETag compare-and-swap, replace semantics, pending flag and versioned deletion. Test stale, missing and invalid versions, payload limits and targeted partition filtering. See separate decision below. |

### Storage compatibility

**Test the persisted representation across development builds.** Seed fixtures with the baseline writers and capture sanitized examples of each supported representation. Keep the refactoring separate from any change that rewrites stored data.

1. Keep `MessageMetadata.cs:24–53` byte-for-byte identity results. `H` is SHA-256 of UTF-8 encoded text rendered as uppercase hexadecimal. Direct handled key is the original ID. Broker handled key is `H(invariant source.Length + ":" + source + id)` using .NET string length and empty source when absent. Storage keys are `H("direct:" + handledKey)` or `H("broker:" + handledKey)`. Receipt owner is `H(applicationSource)`. Keep `route66:handled-v2:{applicationSource}:` and the existing expiration convention. Test Unicode, delimiter collisions, empty producer, digest-shaped Direct IDs and two application sources.
2. Preserve `dbo.route66_inbox`, `dbo.route66_outbox`, `public.route66_inbox`, `public.route66_outbox`, SQL Server `dbo.Route66Sagas`, PostgreSQL `public.route66_sagas`, Mongo collection defaults and `Route66Sagas` in Tables. Preserve database names, primary keys, duplicate constraints, timestamps and units, indexes, lock resource strings, lease IDs, cursor and completion semantics. Preserve Mongo composite key order and distinct `reservation` ObjectId versus `reservationId` string fields.
3. Keep ordinary JSON fields `Kind`, `Contract`, `Id`, `CorrelationId`, `CausationId` and `Data`. Keep configured snapshot options separate from the wire serializer. Preserve a receipt even when the batch is empty. A pending batch is committed and must never be purged. A stale lease must never advance or defer a replacement worker's batch.
4. Preserve saga name, key, owner, instance ID, bounded history, history stored as arrays, null terminal state, version counters and ETags. Keep the existing `InputReceipt` first in the text envelope and the versionless CLR type plus assembly name, payload and conversation fields. For pending messages without `InputReceipt`, allow duplicate recovery only when causation and the sole history key match. Ambiguous work stays with the resender. Maintain random initial version ranges in SQL and MongoDB.
5. Exercise baseline writer → refactored reader → refactored writer → baseline reader for duplicates, pending sends, terminal cleanup and restart. Compare JSON values where the backend normalizes them and exact bytes where prefix checks depend on them. Use isolated stores for both development builds. Preserve app source, names, mappings, converters and routes during the comparison. Investigate any divergence before publishing.

Separately review any new index, collation, identity encoding, serialized type scheme, tombstone, new table layout or data backfill. Present affected objects and records, setup, validation and rollback steps before seeking approval. Switching a contract between Inbox and Outbox changes its receipt history. Drain pending batches and plan the redelivery window explicitly before such a switch.

### Separate decision · Azure Table Storage

**Defer `Inbox.AzureTableStorage` and `Outbox.AzureTableStorage`.** The saga implementation writes its own state, history and pending messages in one entity (`Sagas.AzureTableStorage/AzureTableSagaStateStore.cs:10–39,49–80`). An ordinary handler can write arbitrary business data. A receipt saved beside unrelated writes cannot guarantee atomicity.

A future provider would need a dedicated staged session, a stable partition selector known before activation and a single atomic submission containing receipt creation, every business mutation and any batch data. Restrict them to the same table and partition, one operation per entity, at most 100 entities and a 4 MiB transaction ceiling including overhead. Respect the 1 MiB entity limit and individual property limits. See [entity group transactions](https://learn.microsoft.com/en-us/rest/api/storageservices/performing-entity-group-transactions) and [Table Storage limits](https://learn.microsoft.com/en-us/azure/storage/tables/scalability-targets).

Reserve capacity for the receipt and any batch entities. Reject oversize or cross-partition work before submission. Never split an atomic operation into several requests. Reads cannot be in the write batch. Use conditional versions and account for competing attempts that can both run user code before one insert wins. A pre-handler durable reservation would require a different protocol, including crash expiry and fencing. Document that difference, dispatch discovery, partition hotspots and external side effects in a separate proposal with Azurite and real-service evidence. No packages or reduced transactional claims in this refactor.


## Regression and verification strategy

Follow the repository's xUnit `[Theory]`, AutoFixture, TestStack.BDDfy and Shouldly Given/When/Then/And fixtures. Retain existing skippable integration theories. Add `[Trait("Category", "Integration")]` on every external-infrastructure class or method. Use exact exception types where required. No new `[Fact]` cases or FluentAssertions references. For each discovered defect, first demonstrate it on the intended base, then keep the regression with its fix. Preserve original tests when moving fixtures.

| Existing tests to keep | Add or explicitly verify |
|---|---|
| `MixedSubscriberReceiptTests.cs`, `PostgreSqlSerializerTests.cs` | Both policies, mixed event and decorated command, unreadable fresh/duplicate bodies, simultaneous commit during successful or failed reads, cancellation with success, exception, null and wrong type, one decode through retries, failed probe disposal. Extend the current mixed-event PostgreSQL test to decorated commands with `MaxPoolSize=1` and a serializer sharing the pool. |
| `SagaReceiptRecoveryTests.cs`, `SagaSubscriberChangeTests.cs`, `SagaOnlyCacheTests.cs` | Restart and ownership, per-producer distinction, unselected early cache hit, selected independent hit and miss, old ordinary receipt after removal, replacement cancellation, no restart of completed saga, ignored or normalized decorated keys, registration order and bounded fallback. Include a failing read-only lookup. |
| `DecoratedSagaOutboxTests.cs`, `SagaRecoveryPrefixTests.cs`, `SagaRecoverabilityTests.cs` | Failure before and after the adapter, successful independent save with ordinary rollback, repeated failures, terminal deletion during retries, replacement protection, contiguous prefix and reentrant tail. Assert exact ID, correlation and causation after resend. Add pre-save cancellation and post-save failure controls. |
| `HandlerInboxTests.cs`, `HandlerOutboxTests.cs`, `DualRoleInboxTests.cs` | Nested query self-wait and historical lookup, capture through injected routers and contexts across awaits, buffer close under failure, sibling router isolation, nested child commit and rollback, missing route, query bypass, no subscriber, delayed activation, rollback before backoff and cancellation immediately after acquiring a transaction. |
| `InboxRegistrationTests.cs`, `OutboxSelectionTests.cs`, `OutboxStoreOwnershipTests.cs`, saga registration and schema fixtures | Store factory throws if resolved for an unselected contract. Test borrowed instances across two providers, owned factory singletons disposed once, repeated store rejection and mapping-only contributions. Verify late and explicit subscriber enumeration, delayed first provider resolution, nested calls, config precedence, invalid options and session access outside a handler. |
| `SagaStateStoreContractTests<TFixture>` and existing SQL/Mongo/lease tests | Reuse the saga suite. Add common receipt tests for reserve/commit/rollback, cancellation, waiters, owners, lookup, expiration and cleanup. Add Outbox-specific contracts for ordered claims, lost leases, conditional cursor, defer, empty batches and restart. Run applicable cases for memory, SQL Server, PostgreSQL and MongoDB. Match the suite to the actual store capabilities. |
| Core, Direct, Service Bus and RabbitMQ suites | Preserve mapped-type dispatch, malformed input, query errors and rejection replies, exactly one settlement decision per delivery, retries, scheduling, clock and shutdown. Compare `LogEventTests` and `MetricInstrumentTests` with root tables, verify existing log IDs, spans, trace links, metrics, cache warnings and no message bodies or secrets in diagnostics. |
| New external-consumer and architecture checks | Compile a new execution policy, ordered recovery participant and custom session provider without friend access. Enforce package and namespace dependency rules, no old feature symbols in Core/shared DI, no database drivers in runtime bases and no unintended runtime or project dependency cycles. |

### Concurrency, performance and operational tests

Local Direct baseline on 2aa691f using .NET 10.0.16 Release, tiered compilation off, 8,000 warm-ups then three runs of 20,000 synchronous completions per operation. Median nanoseconds and allocated bytes per call were command 626 / 1120, query 524 / 864, empty event 536 / 936, two transient subscribers 795 / 1224. Use these as indicative measurements only.

- Use barriers, controlled clocks and cancellable timeouts. Prove a waiting replica takes over only after rollback. Verify independent IDs proceed, a cancelled waiter never removes another reservation, and cleanup cannot delete live or replacement work. Verify business writes through a separate connection after commit and rollback. Exercise unknown commit, post-send crash before progress, partial batch restart and resender fairness.
- A single-connection serializer test certifies the **read boundary**. Independent saga persistence and nested Direct business writes may still need another connection while the ordinary transaction is active. Test and document this limit. Do not reorder subscribers or share an unrelated transaction to hide contention.
- Capture comparable Release measurements before and after the pipeline change. Warm up and repeat Direct commands, empty and multi-subscriber events, queries, unselected handlers, fresh mixed envelopes, cache hits, duplicates and local retries. Report allocations, throughput, latency and store/serializer calls. Investigate regressions beyond measured run-to-run variation before merging. Gate zero unnecessary store resolutions, at most one read per delivery, one subscriber enumeration per attempt and no reflection on the warmed path.
- Bound extension caches by registered types. Preserve targeted saga lookup before fallback, per-sweep limits and conflict cancellation. Measure the cost of candidate scans on realistic pending backlogs, particularly JSON text and Azure partitions. Any indexing proposal requires a separate schema review.

## Packaging, CI and documentation

This section records the original design. The [shared release plan](../shared-package-versioning.md) supersedes the per-component versioning and release steps. CI now reports aggregate test counts and keeps raw TRX files on the runner.

1. Keep `src/Directory.Build.props` responsible for targets, metadata, symbols and Source Link, and `src/Directory.Build.targets` for per-component version selection, missing-version failures and README packing. Verify the current conventions work for each new project. Change shared targets only where needed. Set component name, description, tags, references and an individual package README on every new library.
2. In `.github/scripts/release.py` validate project metadata, references and the package/component graph. Use XML parsing for the repository's project declarations, flag unsupported or missing Route66 references, cycles and missing components. Compare expected direct dependencies with actual packed nuspec edges and planned versions. Extend dependency change detection to linked inputs and applicable build files, preserving README-only exclusions. Avoid assuming all components share one version.
3. Add `.github/scripts/tests/test_release.py` with synthetic tag histories and local package fixtures. Cover graph discovery, missing and stale releases, linked-source changes, same-component packages, stable/prerelease rules, malformed tags, absent, extra and wrong-version dependencies and clean consumer restore. No release tags exist in this checkout. Do not create tags or publish to verify behaviour.
4. Pack with distinct synthetic versions using `Route66Versions`. Inspect README, dependencies, symbols and version metadata. Restore minimal consumer projects from an isolated local feed with ordinary third-party dependencies available. Verify in-memory consumers have no SQL/Mongo drivers and one-provider consumers do not acquire sibling providers. Include a complete consumer using all three features.
5. Keep `component-tests.yml` on PRs, pushes to main and manual runs with the current filter and TRX upload. Add Python discovery and offline graph checks here. Preserve reusable `integration-tests.yml`, full Release run, SQL Server opt-in, Mongo replica set and three service settings, RabbitMQ, Azure or Azurite, Azure result verification, cleanup and uploads. Check enabled suites actually ran. Keep `.github/scripts/verify_azure_test_results.py` class names synchronized. Preserve `release.yml` test, verify and publication gates. No changes to cloud resources or publishing permissions.
6. Prepare the first release in dependency order. Publish the Core group first, then transport and feature pairs, then their providers. Verify the full package set from a local feed before publishing. Avoid releasing intermediate development commits.
7. Update [root documentation](../../README.md), each affected runtime, registration, provider and test guide, installation commands, first-use checklist, configuration, diagrams, transaction timelines and recovery examples in the PR that changes them. Update [AGENTS.md](../../AGENTS.md) for the new projects, dependency gates and test commands. The pulled version already specifies Shouldly. Keep previous plans as history.
8. Build and exercise [all four demo families](../../demo/README.md). Retain infrastructure-free Direct, scheduling and withdrawal, mixed saga completion in either order, cross-broker queries, fluent and configured Service Bus startup, RabbitMQ topology and duplicate cache. Existing demos do not enable Inbox or Outbox. Add an opt-in receipt example with explicit transaction enlistment and a first-use walkthrough. Keep external infrastructure optional. Update affected project guides, Mermaid diagrams, demo settings and deployment/test setup including SQL coverage in [the Terraform guide](../../deploy/azure/terraform/README.md).


## Implementation checklist and suggested pull requests

The approved delivery is one branch, `feature/architectural-refactoring`, based on `main` at `2aa691f`. Each review unit below corresponds to one commit reviewed against its parent. Review the cumulative diff against main before recommending the single PR.

| Commit | Work and exit condition | Depends on |
|---|---|---|
| 1 | [x] Characterize the delivery paths and storage fixtures. Establish performance baselines and graph inventory. Verify ordered execution and the external extension fixture with the public APIs in steps 6 and 12. All existing tests and added characterization tests pass. | Approval, verified base |
| 2 | [x] Fix the reproduced self-wait and cancellation paths with bounded failing-then-passing tests. Separate corrections into smaller reviews if needed. Keep the original APIs and data stable in this step. | 1 |
| 3 | [x] Freeze provider settings and route data on completed registration. Prove delayed resolution isolation and additive registration. Replace shared DI transport friend access with supported hooks. | 1 |
| 4 | [x] Introduce neutral typed outgoing capture, route catalog and independent adapter boundaries. Update the router, Outbox, saga sends and recovery together. Remove `OutboxScope` and `IOutgoingBatch`. Verify nested capture, replay and unaffected queries/scheduling. | 2, 3 |
| 5 | [x] Extract delivery identity, dispatch-local state, attempt lifetime and ordered recovery. Move Sagas to the new contracts. Preserve recovery prefix, lifecycle and all storage fixtures. Remove feature-specific recovery names from Core. | 4 |
| 6 | [x] Replace receipt selection and both wrapping callbacks with the exclusive policy and explicit outcomes. Move memoized incoming decisions into the coordinator. Update both policies together, retire the old enum and probes, and enforce the Core/shared DI dependency checks. Verify contention and the PostgreSQL one-connection suite. | 5 |
| 7 | [x] Add release graph, linked-input and package verification tests and CI checks before introducing shared files or shipping new packages. Verify the current package graph as the first fixture. | 1, independently reviewable |
| 8 | [x] Split Inbox and Outbox DI and hosted integration. Move store binding and session hooks, update MongoDB registration and introduce the shared registration vocabulary. Leave SQL implementations in place for this step. Verify ownership, custom providers, memory-only consumers, packages and guides. | 6, 7 |
| 9 | [x] Extract both SQL Server receipt packages and only the demonstrated ADO.NET helpers. Verify provider-specific concurrency, SQL Server row counts, rollback, initialization and package contents. Keep the saga row-count fix with its regression in step 11. | 8 |
| 10 | [x] Extract both PostgreSQL receipt packages, remove remaining dialect switches, and verify competing commits, pool exhaustion, naming and installed dependencies. Leave main libraries free of SQL dialects. | 9 |
| 11 | [x] Align Sagas and MongoDB configuration, lifetime and provider helpers. Remove cross-component friends and complete concurrency contracts and installation examples. Record the Tables deferral. Keep any confirmed database bug fixes individually reviewable. | 8–10 |
| 12 | [x] Validate package setup and demo flows, finish cross-project documentation, run full integration, packaging, performance and architecture checks, and reconcile all acceptance evidence. Avoid deferring inaccurate examples to this PR. | All preceding work |

The [review record](architectural-refactoring-review.md) maps each unit to its checks and any follow-up fixes. The incoming cutover is one coordinated change because splitting cache eligibility, reservation and committed recovery across releases could lose pending work. Release-tooling work can proceed early. Do not mark a task complete until its exit checks have evidence.

### Verification commands after approval

Run targeted tests as changes land. From the repository root run the following before completion, using private process settings only for integration.

```powershell
dotnet build src/Route66.slnx --configuration Release
dotnet test src/Route66.slnx --configuration Release --filter "Category!=Integration"
dotnet test src/Route66.slnx --configuration Release
dotnet format src/Route66.slnx --verify-no-changes --no-restore
python -B -m unittest discover -s .github/scripts -p 'test_*.py' -v
```

- Use the .NET 10 SDK, Python, Docker Desktop and isolated SQL Server, PostgreSQL, transaction-enabled MongoDB replica set, RabbitMQ 4.4 or later and Azurite. Local SQL Server container licence acceptance was supplied. Use the local Service Bus simulator and check management, filters and reply sessions. Avoid its port when publishing RabbitMQ. No real Azure credentials for component tests.
- Verify readiness and all provider-specific opt-ins from [Running the tests](../../README.md#running-the-tests), including separate MongoDB settings. Collect TRX with the workflow logger options, count each suite and investigate every skip or failure. Report a simulator feature gap explicitly if it prevents a test from running. Never substitute an Azure-disabled run for complete evidence. Clean up only temporary resources created for these checks.
- Validate package installation and demo flows alongside test results. Record base and head revisions, commands, counts, environment limits and unresolved risks. Keep connection values, secrets and payloads out of the repository and logs.

### Acceptance criteria

- [x] Core and shared DI contain no optional-feature selection matrix, storage-specific probes, saga lifecycle knowledge, superseded adapters or unnecessary friend dependencies. A sample external extension and independent provider work through public contracts.
- [x] Every path in the behaviour table is covered on the appropriate transports. Delivery identity, deterministic subscriber order, deferred activation, retry scope, cancellation and settlement are preserved. All five reproduced cases have durable regressions.
- [x] Fresh mixed deliveries release lookup resources before reading, read once across retries and allow the final reservation to win. Committed duplicates can recover unreadable input safely. Events without subscribers and queries create no ordinary receipts.
- [x] Business writes, receipts and applicable batches are atomic. Capture restores correctly and respects nested and decorated handlers. Proven duplicates recover only matching work in order. While its receipt is retained, a failure after commit does not rerun the committed business operation.
- [x] The baseline and refactored builds can read each other’s stored data on every supported provider. Enlistment, disposal, conditional writes, worker progress, lease expiry, retention and crash recovery satisfy provider contracts. No unapproved data rewrite or Azure Tables guarantee is introduced.
- [x] All 25 package identities, 17 component assignments and their dependencies verify with the release tooling. Demos and guides use the new APIs. The component workflow remains infrastructure-free and the integration and release workflows retain all gates.
- [x] Build, component, full integration, formatting, Python and package checks have recorded results. Unverified criteria remain unchecked. Report remaining issues in severity order with file and line references.

### Mandatory review before any PR recommendation

Review the complete intended-base diff, including staged, unstaged and untracked work. Inspect the base-to-head diff from the merge base, the pending diff and new file contents. Check correctness, architectural dependencies, transaction and cancellation boundaries, duplicate handling, concurrency, resource ownership, performance, errors, tests, documentation, versioning and package compatibility. Reproduce suspected failures where practical. Fix introduced issues, add regressions, rerun affected checks and review the complete result again. Report remaining findings by severity with file and line references and state which checks could not run. The user authorized 12 local commits. Pushes, tags, publishing and PR creation remain outside this work.

## Approved follow-up after implementation review

The user approved automatic restoration of the two existing filtered SQL Server Outbox indexes on compatible tables. Initialization now checks the pending and completed indexes separately while holding the schema lock. It leaves existing indexes and rows intact. Operators can run the provisioning script before deployment if the application's account cannot create indexes. The baseline development build can still use the table. No other schema or data changes are included.

The last commit also covers automatic and explicit reservation domains, cross-feature self-wait detection and more selective duplicate recovery. See the [follow-up review](architectural-refactoring-review.md#follow-up-review) for the new regressions and measurements.

## Approved decisions

The approved scope includes the fixed execution order and exclusive transaction policy, the six-package split, the explicit single-store convention for each enabled feature, the five behavioural fixes, and the Azure Tables deferral. The implementation may refine names and internal factoring within those boundaries. Return for a separate decision if a change to persisted formats, altered scheduling semantics, weakened atomicity or an additional public persistence package becomes necessary.
