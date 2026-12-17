# Route66 Direct tests

[Execution policy tests](ExecutionPolicyTests.cs) implement a third-party policy and recovery participant without friend access. They exercise single invocation, activation, independent handlers, policy cancellation and the ordered subscriber group.

These tests exercise [Direct](../Late4dTrain.Route66.Direct/README.md) dispatch inside one process. All tests run locally without a broker, database or credentials.

Run from the repository root with the .NET 10 SDK.

```sh
dotnet test src/Late4dTrain.Route66.Direct.Tests
```

## Where to look

- [Fluent dispatch](DirectFluentDispatchTests.cs) covers route declarations, handler lifetimes, duplicate registrations and scoped dependencies. The [command](DirectCommandRegistrationTests.cs), [query](DirectQueryRegistrationTests.cs) and [event](DirectEventRegistrationTests.cs) suites check how many handlers can run and what callers receive.
- [Message context](DirectMessageContextTests.cs), [logs](DirectLoggingTests.cs) and [telemetry](DirectTelemetryTests.cs) follow a conversation through nested calls and handler failures.
- [Scheduling](DirectSchedulingTests.cs) covers due times, cancellation by ID, failures and shutdown. The fixture advances a fake clock, so even long delays can be tested locally.
- [Recoverability](DirectRecoverabilityTests.cs) checks opt-in retries, fresh scopes, message identity and policy selection across registrations. The event tests show why subscribers must tolerate repetition when a later subscriber fails. Retries use zero delay.

To run only the scheduler scenarios, use the class name as a filter.

```sh
dotnet test src/Late4dTrain.Route66.Direct.Tests --filter FullyQualifiedName~DirectSchedulingTests
```
