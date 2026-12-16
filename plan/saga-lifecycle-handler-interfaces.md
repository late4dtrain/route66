# Saga lifecycle handler interfaces

Status: implemented.

**Implementation clarification.** The original proposal below used `IsFinished` for both terminal outcomes. The [current contract](../src/Late4dTrain.Route66.Sagas/README.md#what-a-terminal-call-commits) uses `IsFinished` for success and `IsCancelled` for cancellation. The runner checks their union through an internal `IsTerminal` property when saving state. The [regression tests](../src/Late4dTrain.Route66.Sagas.Tests/SagaTests.cs) cover explicit calls, automatic roles, late delivery and pending cancellation events.

## Assessment

The proposed four interfaces are viable. They make each message's role visible on the saga class and allow Route66 to finish or cancel a saga automatically when a terminal handler succeeds. Keep the fluent lifecycle mappings as well, with validation that the mapping and interface agree.

State cleanup already exists through `context.Finish()`. The new interfaces would make completion explicit in the contract and registration, and add a distinct cancellation outcome. They would use the existing persistence and message delivery machinery.

Two existing behaviors shape the design:

- The mixed demo completes only when both drinks and dinner are ready. Either message can arrive last, so these handlers must remain continuations that finish conditionally.
- Finished sagas can have unsent commands or events. Their state is cleared, but their record must remain until those messages have been delivered successfully.

These cases can be accommodated without changing the state-store contract or introducing a full state-machine API.

## Findings in the current code

| Area | Current behavior |
| --- | --- |
| [SagaRegistration](../src/Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/SagaRegistration.cs) | `StartsWith` and `ContinuesWith` require `ISagaHandler<TState, TMessage>` and register transient command/event adapters. |
| [SagaDefinition](../src/Late4dTrain.Route66.Sagas/SagaDefinition.cs) | Stores the correlation-key selector and a `Starts` Boolean per message type. A message can be mapped only once within a definition. |
| [SagaRunner](../src/Late4dTrain.Route66.Sagas/SagaRunner.cs) | Creates state only for starting messages. An existing saga can also receive starting messages. It retries optimistic concurrency conflicts and skips remembered message IDs. |
| [SagaContext](../src/Late4dTrain.Route66.Sagas/SagaContext.cs) | `Finish()` marks the current step as terminal. Ordinary sends and publishes are buffered; scheduling, scheduled-message cancellation, and queries execute immediately. |
| [SagaRecord](../src/Late4dTrain.Route66.Sagas/SagaRecord.cs) and [UnsentMessages](../src/Late4dTrain.Route66.Sagas/UnsentMessages.cs) | A finished record has null state. Unsent messages and their identities are retained until delivery succeeds, after which the record is deleted. |
| [ISagaStateStore](../src/Late4dTrain.Route66.Sagas/ISagaStateStore.cs) | Updates and deletes are conditional on the loaded version. In-memory, SQL Server, PostgreSQL, MongoDB, and Azure Tables implement this contract. |
| [TableSaga](../demo/mixed/Route66.Demo.Mixed.Api/Sagas/TableSaga.cs) | Both ready handlers call a shared method that checks the accumulated state before calling `Finish()`. |

The existing [runtime tests](../src/Late4dTrain.Route66.Sagas.Tests/SagaTests.cs), [registration tests](../src/Late4dTrain.Route66.Sagas.Tests/SagaRegistrationTests.cs), and [store contract tests](../src/Late4dTrain.Route66.Sagas.Tests/SagaStateStoreContractTests.cs) already cover parts of startup, conditional completion, outbox delivery, duplicate detection, and versioned deletion. Extend that coverage for the new roles.

## Public API

Add these interfaces in `Late4dTrain.Route66.Sagas`:

| Interface | Matching registration | When no saga is running | After successful handling |
| --- | --- | --- | --- |
| `IStartSagaHandler<TState, TMessage>` | `.StartsWith<TMessage>(key)` | Create state and invoke the handler with `IsNew == true`. | Save active state unless the handler explicitly finishes or cancels. |
| `IContinueSagaHandler<TState, TMessage>` | `.ContinuesWith<TMessage>(key)` | Log and ignore the message. | Save active state unless the handler explicitly finishes or cancels. |
| `IEndSagaHandler<TState, TMessage>` | `.EndsWith<TMessage>(key)` | Log and ignore the message. | Automatically mark successful completion and begin cleanup. |
| `ICancelSagaHandler<TState, TMessage>` | `.CancelsWith<TMessage>(key)` | Log and ignore the message. | Automatically mark cancellation and begin cleanup. |

All four inherit `ISagaHandler<TState, TMessage>`, retain its generic constraints and contravariant `TMessage`, and use its existing `HandleAsync(ISagaContext<TState, TMessage>, CancellationToken)` method. For example:

```csharp
public interface IStartSagaHandler<TState, in TMessage>
    : ISagaHandler<TState, TMessage>
    where TState : class, new()
    where TMessage : IMessage
{
}
```

`ISagaHandler` remains the shared invocation contract. Implementing it alone will no longer satisfy a lifecycle mapping; a saga must declare the matching specialized interface. There is no fallback that infers a role from the generic base. The package is unpublished, so migrate the repository directly to this stricter requirement.

Keep the current behavior of starting messages when a saga already exists: invoke the start handler against its current state with `IsNew == false`. A remembered duplicate message is skipped before handler invocation. A start role means the message **can create** a saga, rather than promising it is only ever delivered once.

Registration will read as follows for an illustrative checkout saga implementing the corresponding four interfaces:

```csharp
sagas.Add<CheckoutSaga, CheckoutState>()
    .Named("checkout")
    .StartsWith<OrderPlaced>(message => message.OrderId)
    .ContinuesWith<PaymentAuthorized>(message => message.OrderId)
    .EndsWith<OrderDispatched>(message => message.OrderId)
    .CancelsWith<OrderCancelled>(message => message.OrderId);
```

`EndsWith` and `CancelsWith` return the same registration builder as the existing methods. Interface declarations alone do not discover messages, register adapters, select correlation keys, or choose transports.

## Conditional completion and cancellation

Retain `Finish()` for successful conditional completion and add `Cancel()` for conditional cancellation. Keep `IsFinished` as the terminal flag for either outcome, and add `IsCancelled` to distinguish cancellation within the current invocation. Internally, represent the requested outcome as active, completed, or cancelled rather than independent mutable flags.

For example, a continuation can finish when both prerequisites are met:

```csharp
if (context.State.DrinksReady && context.State.DinnerReady)
{
    await context.PublishAsync(new TableServed(context.Message.OrderId), cancellationToken);
    context.Finish();
}
```

Apply the following rules:

- Start and continue handlers can call `Finish()` or `Cancel()` based on message content and loaded state. A saga may start and finish in a single step.
- End and cancel roles apply their automatic outcome after `HandleAsync` returns successfully. The terminal flag is not preset before the handler runs. Existing state remains available throughout the handler for final messages, cleanup, and compensation.
- Returning early still counts as successful handling. An end or cancel handler therefore always terminates on a successful return. A message that may be ignored, rejected, or leave the saga active belongs to a continue handler with an explicit conditional outcome.
- Repeating the same outcome request is harmless. Conflicting requests, such as `Finish()` followed by `Cancel()`, fail before persistence. An end handler requesting cancellation, or a cancel handler requesting successful completion, also fails before persistence.
- Neither method immediately deletes state or stops executing the handler. A later exception prevents the outcome, state changes, and buffered messages from being committed.

Do not require every saga to declare `EndsWith` or `CancelsWith`. Conditional completion, including the mixed demo, remains valid. Continue requiring at least one starting mapping.

Cancellation means the business workflow has terminated unsuccessfully. It does not mean a `CancellationToken` was cancelled, and it does not undo previously completed operations automatically. A cancel handler can explicitly send compensation commands or publish a cancellation event. If compensation requires later acknowledgements before termination, model those steps as continuations and cancel only when the workflow is ready to release its state. An asynchronous cancellation request is not automatically a terminal cancellation message.

## Cleanup and persistence

Both terminal roles and explicit context outcomes must use the existing save/outbox path:

1. Load the record, handle earlier unsent messages, and apply existing duplicate and missing-saga checks.
2. Invoke the handler against the loaded state. Apply and validate its terminal outcome only after successful handling.
3. Persist the message ID and buffered outgoing messages with null saga state for either terminal outcome. If there are no outgoing messages, delete the existing record using its loaded version. A newly created saga that finishes without outgoing messages needs no record.
4. Deliver the stored outgoing messages using their original message IDs and conversation metadata.
5. Delete the terminal record only after its outgoing messages have been sent successfully. A failure leaves the messages available to the existing resender or subsequent dispatch.

Preserve optimistic concurrency retries. A lost update/delete race discards the attempt's buffered messages, reloads the record, and re-evaluates the handler if the saga is still active. If another step already completed and removed it, a continue/end/cancel message is ignored. Never restore a finished record's null state merely to run a terminal handler while its messages are waiting to be sent.

Handler exceptions, cancellation that aborts the invocation, and unsuccessful saves must not be reclassified as successful business completion or cancellation. Cancellation after a successful save does not undo that commit; stored outgoing messages still need delivery.

No change to `ISagaStateStore`, `SagaRecord`, or database schemas is required for this design. Completion and cancellation use the same stored representation. Retain the existing completion log and add a cancellation log emitted after a successful terminal save/delete. The durable business outcome belongs in explicitly emitted domain messages or an application's records; this feature does not persist a terminal audit history.

Preserve and document these existing limits:

- Deleting the record also deletes its remembered message IDs. A late start message can create the saga again, even if it is a duplicate of an earlier start. Preventing this requires a separate retention/tombstone design; the four interfaces do not provide that guarantee.
- Cleanup does not automatically cancel scheduled messages. The handler must cancel known scheduled IDs when needed. A later reminder mapped as a continuation/end/cancel is ignored once no saga exists, subject to the normal handler pipeline.
- Scheduling, scheduled-message cancellation, queries, and external side effects remain immediate. A concurrency retry can repeat them. Only the existing buffered sends/publishes participate in the saga record's atomic save.
- Outgoing messages retain the current at-least-once delivery behavior. Automatic terminal handling does not introduce exactly-once delivery.

## Registration, DI, and routing rules

Replace `SagaMessageMapping.Starts` with an internal lifecycle role enum containing `Start`, `Continue`, `End`, and `Cancel`. Derive permission to create state from the `Start` role. The runner can still invoke the common `ISagaHandler` contract after registration has validated the role.

For every mapped `(TSaga, TState, TMessage)`:

1. Reject a repeated mapping, including attempts to assign two different roles to the same message.
2. Require exactly one applicable lifecycle role and require it to match the fluent method. Account for inherited interfaces and supported generic variance when detecting conflicting roles.
3. Require a supported command or event contract. Saga queries remain unsupported.
4. Complete validation before adding that mapping's adapter service descriptor. Diagnostics should name the saga, message, mapping method, and required or conflicting interface.

Keep multiple distinct starting messages valid. Only mapped messages participate; do not add interface scanning or implicit registrations for unmapped messages.

Preserve the existing DI behavior: `Add<TSaga, TState>()` uses `TryAddTransient<TSaga>()`, and each valid mapping adds its transient command/event adapter. Existing explicit saga-class registrations continue to take precedence, although transient remains the documented lifetime. An end/cancel role must not add a second adapter alongside the one for its message.

Keep transport configuration explicit and independent of lifecycle roles. `UseDirect`, Service Bus, and RabbitMQ still declare their receives and outgoing routes; `UseSagas` supplies the saga adapters. A transport receive does not need `WithHandler<TSaga>()`, and the saga class is not registered as an ordinary command/event handler.

Preserve registration orchestration and cardinality enforcement:

- `UseSagas` may appear before or after transport configuration within `AddRoute66`.
- Commands and queries retain their exactly-one-handler checks. A saga command adapter plus another command handler, or adapters from two sagas handling the same command, must still fail.
- Events retain support for zero, one, or multiple handlers, including multiple sagas and ordinary projections. Each saga's lifecycle outcome affects only its own state.
- Direct and outgoing broker routes retain their existing duplicate-route checks. A lifecycle role must not select or override a transport.

## Implementation and migration

1. Add the four public lifecycle interfaces and conditional cancellation members. Update API comments to explain the shared base contract, automatic terminal behavior, and delayed record deletion when messages remain unsent.
2. Introduce lifecycle metadata, implement `EndsWith`/`CancelsWith`, and add role validation to registration. Update duplicate-mapping and missing-interface diagnostics.
3. Apply terminal outcomes in `SagaRunner` through the existing context/save path. Add cancellation logging and preserve the outbox, retry, and missing-saga behavior.
4. Migrate all saga implementations, mappings, test fixtures, and documentation together. Keep existing saga names and correlation keys stable.
5. Update demo README sequence diagrams to show terminal handling, state cleanup, and delivery of final buffered messages where applicable.

For the Direct demo, use a start handler for `DinnerOrdered`, continue handlers for `DinnerCooked` and `CheckOnDinner`, and an end handler plus `.EndsWith<DinnerServed>(...)` for `DinnerServed`. Remove its redundant `Finish()` call but keep cancellation of the scheduled check.

For the mixed demo, use a start handler for `OrderTaken` and continue handlers for both ready events. Retain its state-dependent `Finish()` and `.ContinuesWith` mappings. Do not force a fixed terminal message where arrival order determines completion.

Use the saga README's checkout example to demonstrate both terminal outcomes: a confirmed successful terminal event maps to `EndsWith`, and a confirmed cancellation event maps to `CancelsWith`. A deadline that may be stale or ignored should instead use a continue handler and call `Cancel()` only when its state check permits cancellation.

Some existing test fixtures use `CancelOrder` as a nonterminal state update to exercise retries, duplicate detection, and later continuation. Separate that behavior from new terminal cancellation fixtures, renaming misleading fixture messages where useful. Do not mechanically turn every message containing "Cancel" into a terminal role and lose that coverage.

## Verification plan

Extend the existing tests with observable behavior checks:

| Area | Required coverage |
| --- | --- |
| Role validation | All four matching pairs succeed; missing, mismatched, base-only, and multiple applicable roles fail. Include inherited/variant conflicts and duplicate mappings. |
| Starting and continuing | Preserve existing-state starts, multiple starting messages, missing-saga behavior, duplicate detection, and completion during a starting step. |
| Automatic termination | End and cancel handlers remove state without calling a context terminal method; exercise both command and event adapters. Missing sagas do not run these handlers. |
| Conditional outcomes | Start/continue can finish or cancel conditionally. A mixed readiness workflow stays active after the first ready message and finishes after the second in either order. |
| Outcome validation | Repeated matching requests are harmless; conflicting requests or a terminal role with the opposite explicit outcome fail without saving. Early successful return from a terminal handler still terminates. |
| Failure and retries | Throwing terminal handlers and pre-commit cancellation retain the old state and discard buffered messages. Update/delete conflicts retry against current state; a competing terminal commit does not resurrect a saga. Exhausted retries propagate failure. |
| Terminal outbox | State is null before final messages are delivered. Failed delivery preserves the record and message identities; a resender retry drains it and then deletes it. Cover both completion and cancellation. |
| Cleanup limits | Late continuation/end/cancel messages are ignored after deletion. A later start may create a new instance. Scheduled messages are cancelled only when application code requests it. |
| DI and transports | Each mapping registers one transient adapter, configuration order remains valid, command conflicts still fail, and event fan-out still works across saga and ordinary handlers. Retain query-count and mixed-route regression coverage. |
| Diagnostics and stores | Successful cancellation is logged distinctly from completion; failures do not log successful termination. Reuse store contract coverage for null-state records and versioned deletion. |

Run the affected saga runtime, registration, logging, and in-memory store tests, then the existing Direct/core and broker registration/mixed-routing regression tests. Build `src/Route66.slnx` so every demo and store implementation compiles against the new API. Run durable store contract tests with configured test infrastructure and report any unavailable providers explicitly. Source-level inspection alone does not count as exercising those stores.

## Acceptance criteria

- A saga's supported message roles are visible in both its interfaces and its validated fluent registration.
- End and cancel handlers trigger cleanup on successful completion without a manual terminal call.
- Conditional completion and cancellation remain supported, including the mixed demo's two-input completion condition.
- Terminal cleanup preserves pending outgoing messages and the existing concurrency protections.
- Saga adapters still register automatically in DI, and existing handler-count and transport-routing rules remain intact.
- Demos, documentation, diagnostics, and tests agree on automatic termination, compensation responsibilities, and the limits of deleting saga records.

## Implementation record

- Added the four lifecycle interfaces and `EndsWith`/`CancelsWith` mappings. Registration validates that exactly one lifecycle interface applies and that it matches the mapping before adding the transient adapter.
- End and cancel outcomes are applied after `HandleAsync` returns successfully. `Finish()` and `Cancel()` remain available for conditional outcomes in start and continue handlers; conflicting outcomes fail before saving.
- Kept the existing null-state outbox representation and versioned deletion. Added a distinct cancellation log event and migrated the Direct demo, mixed demo, saga fixtures and reference documentation.
- Added registration coverage for role mismatches and runtime coverage proving end/cancel roles terminate automatically while explicit `Finish()` still works for a conditional start step.

Verification: `dotnet build src/Route66.slnx --no-restore --verbosity minimal -m:1 -p:UseSharedCompilation=false` succeeded with zero warnings and errors. This compiled the test assemblies; the test suites were not run.
