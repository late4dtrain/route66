# Health and polling for Route66

Install this package in a Generic Host. Reference the transport and feature packages the application uses. This package adds no broker, database or web dependencies. Health registration is independent of the [management API](../Late4dTrain.Route66.Operations.AspNetCore/README.md).

```csharp
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Operations;
using Microsoft.Extensions.DependencyInjection;

services.AddRoute66Operations("orders", options =>
{
    options.Receiver("board", "order-board");
    options.Receiver("notifier", "notifications", required: false);
    options.UnnamedReceiver("commands", "order-commands");
    options.Worker("outgoing", "outbox");
    options.Work("outgoing-items", "outbox", dueWarning: TimeSpan.FromMinutes(2));
    options.Work("cleanup", "inbox");
    options.Worker("workflows", "sagas");
    options.Work("pending-sagas", "sagas");
    options.Worker("retry", "recovery");
    options.Work("failed", "recovery");
    options.StartupTimeout = TimeSpan.FromMinutes(1);
});
```

Register once per provider. Select only components installed in this host. The first argument is a stable, non-sensitive owner label shared by replicas. Each alias is unique. Owner and alias are 1–64 ASCII letters, digits, dots, hyphens or underscores. Configure up to 128 sources. A named receiver matches its case-sensitive endpoint ID. A durable unnamed route can use its recovery endpoint ID. For an unnamed receiver without a recovery ID, match the exact queue or `topic/Subscriptions/subscription` locally. Only the alias appears in the monitor's measurements. Ambiguous matches fail configuration. Missing probes report unavailable.

`Worker` reads replica-local sweep state. `Work` reads the selected store's counts and timestamps. The built-in roles are `inbox`, `outbox`, `sagas` and `recovery`. A custom store may implement its feature's optional read interface. For a custom worker or store adapter register a singleton `IWorkerProbe` or `IWorkProbe` from Core. Give it a unique role. See [measurement semantics](../Late4dTrain.Route66.Operations/README.md#measurement-contract) before aggregating across replicas.

## Safe polling

Read `IOperationsMonitor.Get(alias)` or `Read()` for immutable cached snapshots. The host polls immediately, then starts a new round every ten seconds with up to ten percent jitter by default. Probe duration counts toward that interval. Each read has a three-second budget. A timed-out probe receives cancellation. There is at most one outstanding read per configured source, including calls that ignore cancellation. Late results are discarded. Make probes cancellation-aware and bound their underlying client timeouts. The injected `TimeProvider` drives sampling, elapsed times and health thresholds.

Optional native broker measurements come from a separate host-supplied read-only callback. For example, given a function `readBacklog` returning `Task<long?>`, add `options.Broker("board-depth", async token => new BrokerSample(await readBacklog(token), null))`. Use a separate monitoring identity. Return null for unsupported dimensions or unavailable permission. Delivery clients do not need management access. Errors produce a bounded status and log event 9001 on loss, then 9002 on recovery. HTTP and metric callbacks never poll.

## Health decisions

Query `HealthCheckService` by the `live` and `ready` tags. The registered names are `route66.live` and `route66.ready`. See [the mixed API](../../demo/mixed/Route66.Demo.Mixed.Api/Program.cs) for explicit status-only HTTP mapping.

- Liveness checks the process. Broker and store failures cannot cause a restart through this check.
- Producer-only and Direct-only hosts need no receivers. An idle active receiver stays healthy. Required receivers and workers must first become active or complete a sweep. Readiness stays unhealthy during this wait. An unknown starting state changes to `startup_timeout` after 30 seconds by default.
- Temporary loss after startup or a pressure pause degrades health for the recovery grace period, 30 seconds by default. Changing the failure reason does not restart the grace period. A failed probe cannot make an unready host ready. Invalid handlers, shutdown, faults and stale required samples fail readiness immediately. Optional failures, overdue work and quarantine degrade it. Required unhealthy or unknown components take precedence.
- Worker freshness uses the last completed sweep, including an empty one. It expires at the longer of the stale window and three worker intervals. Compare last progress with due work before diagnosing a stall. Saga resending normally waits one interval before the first sweep.
- A failed probe hides previous counts immediately. Its last observation timestamp remains visible. An observation is stale at 45 seconds by default. Make `StaleAfter` longer than the maximum jittered interval plus the timeout. Set `StartupTimeout` above the slowest first sweep plus one poll. Adjust `RecoveryGrace` to actual restart and reconnection budgets.

Readiness alone cannot pause intake. Use the transport lifecycle API for a deliberate drain. The [incident guide](../../docs/operations.md) covers recovery and alerts.

### Receive path health

An active processor can report a persistent receive interruption. The optional `IReceivePathProbe` supplies a count and timestamp without broker I/O. The default `ReceiveFailureThreshold` is three errors (minimum two). The default `ReceiveFailureDuration` is 30 seconds from the first error (zero to one day). Set these options alongside `RecoveryGrace` inside `AddRoute66Operations`. Registration takes a copy.

With both thresholds met, the cached observation reports `receive_failed`. The grace period begins at the later of the poll that first observes the count threshold and the end of the failure duration. Required receivers degrade during grace (30 seconds by default), then become unhealthy. A change of error or a failed probe cannot restart grace. Optional receivers remain degraded. Liveness stays independent. An idle receiver needs no message traffic to remain healthy. See the [runbook](../../docs/operations.md#distinguish-idle-intake-from-a-failed-receive-path) for polling and alert timing.

Inspect [the Service Bus receive path](../Late4dTrain.Route66.AzureServiceBus/README.md#receiver-lifecycle) for evidence that clears the fault. A successful depth sample cannot clear an interrupted receiver. Existing probes implementing only `IReceiverProbe` retain their lifecycle checks.
