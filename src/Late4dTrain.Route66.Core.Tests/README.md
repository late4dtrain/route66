# Route66 Core tests

[Named endpoint tests](EventEndpointTests.cs) cover retry precedence, contract conversion, receipt lookup, deliberate filtering and scoped duplicate recovery. [Event metadata tests](EventMetadataTests.cs) cover custom serializers, extension budgets, child propagation, callback faults and invalid AMQP identity headers. The [replay fixture](../Late4dTrain.Route66.Recovery.Tests/EventReplayTests.cs) verifies retained work after a filter change.

[Delivery identity vectors](DeliveryIdentityTests.cs) cover persisted keys for Direct, absent broker sources and Unicode. [Provider isolation](ProviderIsolationTests.cs) checks settings and routes before and after additional registrations. [Outgoing capture](OutgoingCaptureTests.cs) checks restoration across awaits and rejects escaped sends.

These tests exercise the shared [Core](../Late4dTrain.Route66.Core/README.md) messaging contracts and the code that processes incoming messages. They run locally without a broker, database or credentials.

Run from the repository root with the .NET 10 SDK.

```sh
dotnet test src/Late4dTrain.Route66.Core.Tests
```

## Where to look

| Behaviour | Tests |
|---|---|
| CloudEvents headers, type names, correlation and tracing | [Reading AMQP properties](AmqpCloudEventReaderTests.cs), [creating envelopes](MessageEnvelopeFactoryTests.cs), [message names](MessageTypeNamesTests.cs), [tracing](CloudEventTracingTests.cs) |
| Handler errors, rejection and duplicate deliveries | [Received messages](ReceivedMessageProcessorTests.cs), [remembering handled messages](HandledMessageTests.cs) |
| Backoff, jitter, cancellation, classification, settlement and retries | [Policy and controlled clock](RecoverabilityPolicyTests.cs), [received commands, events and queries](ReceivedMessageRecoverabilityTests.cs) |
| Query failures, timeouts and cancellation | [Answering queries](QueryAnsweringTests.cs), [waiting for answers](PendingQueriesTests.cs) |
| Applying settings and resolving message types | [Configuration](Route66ConfigurationTests.cs), [envelope settings](Route66EnvelopeSettingsTests.cs) |

[LogEventTests](LogEventTests.cs) and [MetricInstrumentTests](MetricInstrumentTests.cs) compare the registered diagnostics with the tables in the [repository README](../../README.md). Keep the test output inside the checkout so the fixtures can find that file. Update the tables alongside any changes to those diagnostics.
