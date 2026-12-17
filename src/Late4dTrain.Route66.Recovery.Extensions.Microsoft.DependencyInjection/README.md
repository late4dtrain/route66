# Recovery registration and worker

Register `UseRecovery` once with an explicit Route66 `Source`, one store and a stable `DurableRetry` ID per participating broker entity. Register the transport on the same service collection. [The runtime guide](../Late4dTrain.Route66.Recovery/README.md) shows the complete receiver and operator procedures. Registering only the configuration section does not enable recovery.

Pass the Route66 section to `AddRoute66`. The optional `Recovery` subsection binds to `options.Policy`. Code overrides configuration. The separate `Recoverability` section controls local attempts made before each handoff.

| Setting | Default | Meaning |
| --- | --- | --- |
| `MaxAttempts` | 5 | Delayed worker invocations per budget, each including local retries |
| `MaxAge` | 1 day | Maximum elapsed time since the initial failure or latest resume |
| `InitialDelay`, `MaxDelay` | 1 minute, 1 hour | Delayed retry bounds |
| `BackoffMultiplier`, `JitterRatio` | 2, 0.2 | Exponential growth and proportional random variation |
| `LeaseDuration` | 2 minutes | Renewable claim, renewed at one third of the duration |
| `PollInterval` | 10 seconds | Wait between worker sweeps |
| `BatchSize` | 20 | Maximum deliveries and completed markers per sweep |
| `Retention` | 7 days | Completed marker retention after a successful replay |
| `MaxBodyBytes` | 1,048,576 | Maximum body for a handoff or manual import, capped at 8 MiB |
| `EnsureCreated` | false | Provision the selected store at startup or first manual operation |

Set the body limit to accommodate the broker's accepted messages. An oversize failure stays at its source. Keep replica clocks synchronised. Database transitions compare the observed revision and lease deadline. A lost lease stops the worker from recording progress even if a handler ignores cancellation.

Use `options.UseInMemoryStoreForTests()` only for isolated tests. It explicitly allows a volatile handoff that disappears on process exit. A custom `IRecoveryStore` must report durable writes and support conditional updates. An existing store passed to `UseStore(instance)` remains caller-owned. A factory registered with `UseStore(factory)` is container-owned.
