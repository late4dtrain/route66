# Testing Route66 Operations

Run `dotnet test src/Late4dTrain.Route66.Operations.Tests -c Release --filter "Category!=Integration"` for local checks. [Observation tests](ObservationTests.cs) use an injected clock, receiver state changes, worker sweeps and simulated exporter failures. The [HTTP tests](Management/HttpTests.cs) exercise explicit mapping and bounded request handling. [Authorisation tests](Management/AuthorizationTests.cs) cover cross-owner isolation, per-action grants, cancellation and audit integrity.

For the [restart drill](Management/IncidentTests.cs), provide disposable SQL Server, PostgreSQL and MongoDB resources using the [solution test settings](../../README.md#running-the-tests). Run all tests with TRX output and verify each provider row. The broker suites separately exercise native import and the lifecycle probes against Service Bus and RabbitMQ. No integration connection is needed to test read-only routing, fake clock expiry or an ambiguous resume response.

See the [incident guide](../../docs/operations.md) for operator actions and the [mixed demo](../../demo/mixed/README.md#operations-exercise) for a synthetic order across both brokers.
