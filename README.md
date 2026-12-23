# Route66

Route66 is a message routing library for .NET that decouples message senders from their handlers via a transport abstraction. Each message type is routed to one transport: handled in the same process, or sent through Azure Service Bus or RabbitMQ as a CloudEvent. This document covers the shared concepts and the Direct setup.

**Route66 is preparing for its first public release.** Start with [project references from a source checkout](#installing) or run one of the [demos](demo/README.md).

## Start here

| I want to… | Read or run |
|---|---|
| Send a first message without infrastructure | [Direct console example](src/Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/README.md#dispatch-a-command) |
| Connect a command, event and query | [Define the contracts](src/Late4dTrain.Route66.Core/README.md) and [register the application](src/Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/README.md) |
| Use a broker | [Service Bus worker](src/Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection/README.md) or [RabbitMQ subscriber](src/Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection/README.md) |
| Size a worker or send a batch | [Capacity and batching](#capacity-and-batching), [load driver](perf/README.md) and [measurements](perf/results/README.md) |
| Complete or cancel a saga | [Decide inside the handler](src/Late4dTrain.Route66.Sagas/README.md#finish-or-cancel-from-a-handler) or [map a final event](src/Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/README.md#automatic-completion-and-cancellation) |
| Keep distinct workflow keys separate | [Choose a saga key format](src/Late4dTrain.Route66.Sagas/README.md#choosing-a-key-format) · [SQL Server exact keys](src/Late4dTrain.Route66.Sagas.SqlServer/README.md#exact-keys) |
| Protect a required event subscription | [Require a handler](#require-an-event-handler-on-a-broker-receiver) · [Check broker destinations](build/broker-routes.md) · [Require a RabbitMQ route](src/Late4dTrain.Route66.RabbitMq/README.md#requiring-a-route) |
| Retry a failed consumer or inspect dead letters | [Durable recovery](#durable-broker-recovery) · [Recovery runbook](src/Late4dTrain.Route66.Recovery/README.md#recovery-runbook) |
| Monitor a subscriber and repair a quarantined item | [Operations](#monitoring-and-incident-response) · [Incident guide](docs/operations.md) |
| Isolate subscribers or deploy an event version | [Named event endpoints](#named-event-endpoints) · [Contract upgrades and ordering](src/Late4dTrain.Route66.Core/README.md#event-contracts-and-metadata) · [Broker demos](demo/README.md#one-event-two-independent-subscribers) |
| Skip redeliveries and commit application data | [Standalone durable inbox](src/Late4dTrain.Route66.Inbox/README.md) · [MongoDB sessions](src/Late4dTrain.Route66.Inbox.MongoDb/README.md) |
| Commit application data and messages together | [Producer and handler outbox](src/Late4dTrain.Route66.Outbox/README.md) · [EF Core transactions](src/Late4dTrain.Route66.Outbox.EntityFrameworkCore/README.md) · [MongoDB sessions](src/Late4dTrain.Route66.Outbox.MongoDb/README.md) |
| Run a complete application | [Demo setup and project guides](demo/README.md), including a [mixed workflow](demo/mixed/README.md) using all three transports |
| Set up persistence for the first time | [Choose and configure a store](#store-registration-and-configuration) · [Before the first delivery](#before-the-first-delivery) |
| Verify a change | [Build and test the solution](#running-the-tests) |

**On this page**

| | |
|---|---|
| **Getting started** | [Packages](#packages) · [Installing](#installing) · [Message types](#message-types) · [Handlers](#handlers) · [Registration](#registration) |
| **Sending and receiving** | [Combining transports](#combining-transports) · [Scheduling](#scheduling) · [Receiving from brokers](#receiving-from-brokers) · [Recoverability](#handler-retries-and-recoverability) · [Queries over brokers](#queries-over-brokers) · [Creating queues, topics and subscriptions](#creating-queues-topics-and-subscriptions) |
| **Durability** | [Inbox](#standalone-durable-inbox) · [Outbox](#transactional-outbox-for-ordinary-handlers) · [Store registration](#store-registration-and-configuration) · [Recovery](#messages-delivered-more-than-once) |
| **Settings** | [Configuration: appsettings.json and environment variables](#configuration-appsettingsjson-and-environment-variables) |
| **Operating it** | [Logging](#logging) · [Tracing and metrics](#tracing-and-metrics) · [Message format (CloudEvents)](#message-format-cloudevents) · [Routing constraints and error behaviour](#routing-constraints-and-error-behaviour) |
| **Working on it** | [Testing your handlers](#testing-your-handlers) · [Running the tests](#running-the-tests) · [Releasing](#releasing) · [Project structure](#project-structure) |

## Packages

| Package | Description |
|---|---|
| [`Late4dTrain.Route66.Core`](src/Late4dTrain.Route66.Core/README.md) | Message, handler, router and transport contracts, dispatch and receive processing |
| [`Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection`](src/Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/README.md) | `AddRoute66`, shared configuration and handler registration |
| [`Late4dTrain.Route66.Direct`](src/Late4dTrain.Route66.Direct/README.md) | Dispatch and schedule work in the same process |
| [`Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection`](src/Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/README.md) | `UseDirect` and local route declarations |
| [`Late4dTrain.Route66.Serialization.SystemTextJson`](src/Late4dTrain.Route66.Serialization.SystemTextJson/README.md) | Default broker message serializer and contract compatibility |
| [`Late4dTrain.Route66.AzureServiceBus`](src/Late4dTrain.Route66.AzureServiceBus/README.md) | Queues, topics, subscriptions and query replies |
| [`Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection`](src/Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection/README.md) | `UseAzureServiceBus`, entity setup and hosted receivers |
| [`Late4dTrain.Route66.RabbitMq`](src/Late4dTrain.Route66.RabbitMq/README.md) | Queues, exchanges, bindings and query replies |
| [`Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection`](src/Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection/README.md) | `UseRabbitMq`, topology and hosted consumers |
| [`Late4dTrain.Route66.Sagas`](src/Late4dTrain.Route66.Sagas/README.md) | Lifecycle decisions, retries, buffered messages and in-memory storage |
| [`Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection`](src/Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/README.md) | `UseSagas`, lifecycle mappings and store setup |
| [`Late4dTrain.Route66.Sagas.SqlServer`](src/Late4dTrain.Route66.Sagas.SqlServer/README.md) | SQL Server saga state and pending sends |
| [`Late4dTrain.Route66.Sagas.PostgreSql`](src/Late4dTrain.Route66.Sagas.PostgreSql/README.md) | PostgreSQL saga state and pending sends |
| [`Late4dTrain.Route66.Sagas.MongoDb`](src/Late4dTrain.Route66.Sagas.MongoDb/README.md) | MongoDB saga state and pending sends |
| [`Late4dTrain.Route66.Sagas.AzureTableStorage`](src/Late4dTrain.Route66.Sagas.AzureTableStorage/README.md) | Saga state, history and pending sends in one Azure Tables entity |
| [`Late4dTrain.Route66.Inbox`](src/Late4dTrain.Route66.Inbox/README.md) | Receipt and transaction contracts, execution policy, maintenance and in-memory store |
| [`Late4dTrain.Route66.Inbox.Extensions.Microsoft.DependencyInjection`](src/Late4dTrain.Route66.Inbox.Extensions.Microsoft.DependencyInjection/README.md) | `UseInbox`, store selection, scoped sessions and scheduled cleanup |
| [`Late4dTrain.Route66.Inbox.SqlServer`](src/Late4dTrain.Route66.Inbox.SqlServer/README.md) | SQL Server receipts and enlisted business writes |
| [`Late4dTrain.Route66.Inbox.PostgreSql`](src/Late4dTrain.Route66.Inbox.PostgreSql/README.md) | PostgreSQL receipts and enlisted business writes |
| [`Late4dTrain.Route66.Inbox.MongoDb`](src/Late4dTrain.Route66.Inbox.MongoDb/README.md) | MongoDB receipts and enlisted business writes |
| [`Late4dTrain.Route66.Outbox`](src/Late4dTrain.Route66.Outbox/README.md) | Producer operations, transactional capture, durable schedules, ordered dispatch and in-memory store |
| [`Late4dTrain.Route66.Outbox.Extensions.Microsoft.DependencyInjection`](src/Late4dTrain.Route66.Outbox.Extensions.Microsoft.DependencyInjection/README.md) | `UseOutbox`, store selection, scoped sessions and hosted dispatch |
| [`Late4dTrain.Route66.Outbox.SqlServer`](src/Late4dTrain.Route66.Outbox.SqlServer/README.md) | SQL Server receipts, enlisted business writes and outgoing batches |
| [`Late4dTrain.Route66.Outbox.PostgreSql`](src/Late4dTrain.Route66.Outbox.PostgreSql/README.md) | PostgreSQL receipts, enlisted business writes and outgoing batches |
| [`Late4dTrain.Route66.Outbox.MongoDb`](src/Late4dTrain.Route66.Outbox.MongoDb/README.md) | MongoDB receipts, enlisted business writes and outgoing batches |
| [`Late4dTrain.Route66.Outbox.EntityFrameworkCore`](src/Late4dTrain.Route66.Outbox.EntityFrameworkCore/README.md) | Stage producer work in a caller-owned EF Core relational transaction |
| [`Late4dTrain.Route66.Recovery`](src/Late4dTrain.Route66.Recovery/README.md) | Deferred broker deliveries, quarantine, inspection and conditional resume |
| [`Late4dTrain.Route66.Recovery.Extensions.Microsoft.DependencyInjection`](src/Late4dTrain.Route66.Recovery.Extensions.Microsoft.DependencyInjection/README.md) | Register the incoming recovery policy and worker |
| [`Late4dTrain.Route66.Recovery.PostgreSql`](src/Late4dTrain.Route66.Recovery.PostgreSql/README.md) | PostgreSQL recovery store |
| [`Late4dTrain.Route66.Recovery.SqlServer`](src/Late4dTrain.Route66.Recovery.SqlServer/README.md) | SQL Server recovery store |
| [`Late4dTrain.Route66.Recovery.MongoDb`](src/Late4dTrain.Route66.Recovery.MongoDb/README.md) | MongoDB recovery store |
| [`Late4dTrain.Route66.Operations`](src/Late4dTrain.Route66.Operations/README.md) | Cached health observations and in-process management contracts |
| [`Late4dTrain.Route66.Operations.Extensions.Microsoft.DependencyInjection`](src/Late4dTrain.Route66.Operations.Extensions.Microsoft.DependencyInjection/README.md) | Polling, operational metrics and tagged health checks |
| [`Late4dTrain.Route66.Operations.Recovery`](src/Late4dTrain.Route66.Operations.Recovery/README.md) | Conditional repair of quarantined broker deliveries |
| [`Late4dTrain.Route66.Operations.AspNetCore`](src/Late4dTrain.Route66.Operations.AspNetCore/README.md) | Explicit, authorised ASP.NET Core management routes on .NET 10 |

### Package dependencies

Arrows point to dependencies. `DI` abbreviates `Extensions.Microsoft.DependencyInjection`. Each provider references its own feature and registration package. For example, adding `Inbox.PostgreSql` installs the Inbox runtime and Inbox DI along with Npgsql. It brings in no Outbox, Sagas or other database provider.

```mermaid
flowchart TD
    TDI["Direct DI"] --> T["Direct"]
    BDI["Broker DI"] --> B["AzureServiceBus or RabbitMq"]
    TDI --> D["Shared DI and endpoint registration"]
    BDI --> D
    TDI --> C["Core dispatch, event metadata and contract selection"]
    BDI --> C
    T --> C
    B --> C
    B --> J["Serialization.SystemTextJson"]
    J --> C
    D --> C
    IP["Inbox.SqlServer / PostgreSql / MongoDb"] --> ID["Inbox DI"]
    IP --> I["Inbox"]
    ID --> I
    ID --> D
    I --> C
    OP["Outbox.SqlServer / PostgreSql / MongoDb"] --> OD["Outbox DI"]
    OP --> O["Outbox"]
    EF["Outbox.EntityFrameworkCore"] --> O
    EF --> EFR["Microsoft.EntityFrameworkCore.Relational"]
    OD --> O
    OD --> D
    O --> C
    RP["Recovery.SqlServer / PostgreSql / MongoDb"] --> RD["Recovery DI"]
    RP --> R["Recovery"]
    RD --> R
    RD --> D
    R --> C
    M["Operations"] --> C
    MD["Operations DI and health checks"] --> M
    MR["Operations.Recovery"] --> M
    MR --> R
    MA["Operations.AspNetCore"] --> M
    MA --> FW["Microsoft.AspNetCore.App"]
    SP["Sagas.SqlServer / PostgreSql / MongoDb / AzureTableStorage"] --> SD["Sagas DI"]
    SP --> S["Sagas"]
    SD --> S
    SD --> D
    S --> C
```

For guidance on where to put new functionality, see [Project separation](#project-separation).

## Installing

From an application directory next to the `route66` checkout, reference the projects you need under `src/`. Project directories have the same names as the [packages](#packages). For example, use these references for the [in-memory saga quick start](src/Late4dTrain.Route66.Sagas/README.md#quick-start).

```sh
dotnet add reference ../route66/src/Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection
dotnet add reference ../route66/src/Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection
dotnet add package Microsoft.Extensions.DependencyInjection
```

For a durable store, add the corresponding provider project. For example, `dotnet add reference ../route66/src/Late4dTrain.Route66.Inbox.PostgreSql` includes Inbox registration and Npgsql.

**Using a NuGet feed.** The Route66 package commands in these guides require a configured feed containing those packages. To check the packages locally without publishing, run the [package smoke test](#verifying-packages-locally). For a feed-based application using Direct and RabbitMQ, install both transport DI packages.

```sh
dotnet add package Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection
dotnet add package Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection
```

| To | Reference | It brings |
|---|---|---|
| Handle messages in the same process | `Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection` | `.Direct`, `.Core`, `.Extensions.Microsoft.DependencyInjection` |
| Send and receive over Azure Service Bus | `Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection` | `.AzureServiceBus`, `.Serialization.SystemTextJson`, and the core packages |
| Send and receive over RabbitMQ | `Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection` | `.RabbitMq`, `.Serialization.SystemTextJson`, and the core packages |
| Run sagas, with state in memory | `Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection` | `.Sagas` and the core packages |
| Keep saga state in a database | `Late4dTrain.Route66.Sagas.SqlServer`, `.Sagas.PostgreSql`, `.Sagas.MongoDb` or `.Sagas.AzureTableStorage` | the sagas packages, and the store's driver |
| Test ordinary receipts and buffering in memory | `Late4dTrain.Route66.Inbox.Extensions.Microsoft.DependencyInjection` or `Late4dTrain.Route66.Outbox.Extensions.Microsoft.DependencyInjection` | The selected feature with a process-local store and no database driver |
| Commit a receipt with business writes | `Late4dTrain.Route66.Inbox.SqlServer`, `.Inbox.PostgreSql` or `.Inbox.MongoDb` | Inbox, its DI package and the selected driver |
| Commit outgoing messages with business writes | `Late4dTrain.Route66.Outbox.SqlServer`, `.Outbox.PostgreSql` or `.Outbox.MongoDb` | Outbox, its DI package and the selected driver |
| Defer failed broker deliveries | `Late4dTrain.Route66.Recovery.PostgreSql`, `.Recovery.SqlServer` or `.Recovery.MongoDb` | Recovery, its DI package and the selected database driver |
| Use an EF Core transaction | `Late4dTrain.Route66.Outbox.EntityFrameworkCore` alongside `.Outbox.SqlServer` or `.Outbox.PostgreSql` | The adapter brings in Outbox and EF Core Relational. The application selects the matching EF database provider. |

For example, a receiving application that uses Direct and a PostgreSQL outbox needs these Route66 packages.

```sh
dotnet add package Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection
dotnet add package Late4dTrain.Route66.Outbox.PostgreSql
```

For a library that defines messages or handlers, reference `Late4dTrain.Route66.Core`. To implement a custom store, reference the corresponding `Inbox`, `Outbox`, `Recovery` or `Sagas` base package. The feature DI packages provide `UseInbox`, `UseOutbox`, `UseRecovery` and `UseSagas`. Each durable provider supplies its own `Use…Store` extension, driver and schema setup.

The optional EF Core and Operations ASP.NET Core adapters target `net10.0`. All other libraries target `netstandard2.1`. The demos and tests use .NET 10. Check that the selected transport and persistence drivers support your application runtime. .NET Framework cannot load .NET Standard 2.1 libraries.

**What they depend on:** the `Microsoft.Extensions.*` abstractions at 8.0.x, so an application on .NET 8 or later uses its own versions without being held back. Besides those:

| Package | Also depends on |
|---|---|
| `Late4dTrain.Route66.Core` | `System.Diagnostics.DiagnosticSource` 9.0.x, `Microsoft.Bcl.TimeProvider` |
| `Late4dTrain.Route66.Serialization.SystemTextJson`, `.Sagas`, `.Outbox`, `.Recovery` | `System.Text.Json` 8.0.x |
| `Late4dTrain.Route66.AzureServiceBus` | `Azure.Messaging.ServiceBus` 7.18.x |
| `Late4dTrain.Route66.RabbitMq` | `RabbitMQ.Client` 7.2.x |
| `Late4dTrain.Route66.Sagas.SqlServer`, `.Inbox.SqlServer`, `.Outbox.SqlServer`, `.Recovery.SqlServer` | `Microsoft.Data.SqlClient` 5.2.x |
| `Late4dTrain.Route66.Sagas.PostgreSql`, `.Inbox.PostgreSql`, `.Outbox.PostgreSql`, `.Recovery.PostgreSql` | `Npgsql` 8.0.x |
| `Late4dTrain.Route66.Sagas.MongoDb`, `.Inbox.MongoDb`, `.Outbox.MongoDb`, `.Recovery.MongoDb` | `MongoDB.Driver` 3.13.x |
| `Late4dTrain.Route66.Outbox.EntityFrameworkCore` | `Microsoft.EntityFrameworkCore.Relational` 10.0.x |
| `Late4dTrain.Route66.Sagas.AzureTableStorage` | `Azure.Data.Tables` 12.13.x and `System.Text.Json` 10.0.16 or later |

All Route66 packages share one [release version](#releasing). Install the packages your application uses and keep direct Route66 references on that version. Each package declares the same version as the minimum for its Route66 dependencies. NuGet resolves only the dependencies of the packages you select.

**A container is required.** Route66 resolves handlers through `IServiceScopeFactory`, so it needs `Microsoft.Extensions.DependencyInjection` or another container that implements those abstractions. Receiving from a broker also needs the .NET Generic Host, or ASP.NET Core, to start and stop the receive loops; without one, see the per-transport guides for the `Ensure…CreatedAsync` and receive-loop methods you can call yourself.

### Namespaces

Route66's types sit under `Late4dTrain.Route66`, not under `Microsoft.Extensions.*`, so `AddRoute66` needs a `using` of its own:

```csharp
using Late4dTrain.Route66.DependencyInjection;   // AddRoute66, UseDirect, UseAzureServiceBus, UseRabbitMq, UseSagas, UseInbox, UseOutbox
using Late4dTrain.Route66.Abstractions.Messages; // ICommand, IEvent, IQuery<TResult>, IMessage
using Late4dTrain.Route66.Abstractions.Handlers; // ICommandHandler<>, IEventHandler<>, IQueryHandler<,>, IMessageContext<>, IQueryContext<>
using Late4dTrain.Route66.Abstractions.Routers;  // ICommandRouter, IEventRouter, IQueryRouter, IRoute66Router
```

And, where you need them:

| Namespace | Holds |
|---|---|
| `Late4dTrain.Route66.Batching` | `IBatchRouter`, `BatchItem<T>`, `BatchLimits`, `BatchOutcome`, `BatchStatus`, `BatchCanceledException` and `IBatchTransport` |
| `Late4dTrain.Route66.Capacity` | `BrokerCapacityOptions`, `BrokerOverloadedException`, `DestinationGate` and `AdmissionLease` |
| `Late4dTrain.Route66.Execution` | `IHandlerExecutionPolicy`, `HandlerAttempt<T>`, `DeliveryInfo`, `IDuplicateRecovery<T>` and `IOutgoingMessageCapture` |
| `Late4dTrain.Route66.Messaging` | `DeliveryIdentity`, `MessageScope`, `ScheduledMessage`, `[MessageType]`, `MessageContext<>`, `MessageMetadata` |
| `Late4dTrain.Route66.Querying` | `BrokerQueryOptions`, `QueryTimeoutException`, `QueryFailedException`, `QueryFailure`, `QueryReplyPolicy` |
| `Late4dTrain.Route66.Receiving` | `IHandledMessageStore`, `IReceiverProbe`, `IDeadLetterImporter` |
| `Late4dTrain.Route66.Diagnostics` | `Route66Telemetry`, `IWorkProbe`, `IWorkerProbe`, `WorkSample`, `WorkerSample` |
| `Late4dTrain.Route66.Operations` | `IOperationsMonitor`, `Observation`, `OperationsOptions`, `Route66Management`, `ManagementAuthorization` |
| `Late4dTrain.Route66.Operations.Recovery` | `RecoveryManagementEndpoint` |
| `Late4dTrain.Route66.Sagas` | Lifecycle saga handlers, `ISagaContext<,>`, `ISagaStateStore`, `SagaMissingState`, `SagaSendRetryPolicy`, `SagaRecoveryOperations` |
| `Late4dTrain.Route66.Inbox` | `IInboxSession`, `IInboxSessionAccessor`, `IInboxStore`, `IInboxTransaction`, `IInboxReceiptLookup`, `InboxMaintenance` |
| `Late4dTrain.Route66.Inbox.MongoDb` | `IMongoDbInboxSession`, `MongoDbInboxStore` |
| `Late4dTrain.Route66.Outbox` | `IProducerOutbox`, `IOutboxWriter`, `IOutboxScheduler`, `IOutboxSession`, `IOutboxSessionAccessor`, `IOutboxStore`, `IOutboxTransaction`, `IOutboxReceiptLookup`, `OutboxDispatcher`, `IOutboxRecoveryStore`, `OutboxRecovery`, `OutboxFailure` |
| `Late4dTrain.Route66.Recovery` | `RecoveryDispatcher`, `RecoveryPolicy`, `RecoverySummary`, `IRecoveryStore`, `RecoveryAudit` |
| `Late4dTrain.Route66.Outbox.EntityFrameworkCore` | `StageAsync` extension for a relational `DbContext` |
| `Late4dTrain.Route66.Outbox.MongoDb` | `IMongoDbOutboxSession`, `MongoDbOutboxStore` |
| `Late4dTrain.Route66.Serialization.SystemTextJson` | `SystemTextJsonMessageSerializer` |

---

## Message types

All messages implement `IMessage`, an empty marker interface: a message carries only its own data. Its ID, correlation ID and causation ID travel alongside it. With Direct, they travel on the handler's context; on a broker they are CloudEvents attributes. See [Correlation and causation](#correlation-and-causation).

| Interface | Purpose |
|---|---|
| `ICommand` | A fire-and-forget instruction that mutates state |
| `IEvent` | A notification that something has happened (fan-out to zero or more handlers) |
| `IQuery<TResult>` | A read request that returns a typed result |

```csharp
public sealed record CreateDinner(Guid DinnerId) : ICommand;

[MessageType("com.late4dtrain.dinner.created.v1")]
public sealed record DinnerCreated(Guid DinnerId) : IEvent;

public sealed record GetDinner(Guid DinnerId) : IQuery<DinnerDetails>;
```

---

## Handlers

| Interface | Receives | Constraint |
|---|---|---|
| `ICommandHandler<TCommand>` | `IMessageContext<TCommand>` | Exactly **one** per command type |
| `IQueryHandler<TQuery, TResult>` | `IQueryContext<TQuery>` | Exactly **one** per query type |
| `IEventHandler<TEvent>` | `IMessageContext<TEvent>` | Zero or more per event type |

A handler receives a context rather than just the message:

- `context.Message` is the message (`context.Query` for a query).
- `context.MessageId`, `context.CorrelationId` and `context.CausationId` say where the message sits in its conversation; see [Correlation and causation](#correlation-and-causation).
- `IMessageContext` is also an `IRoute66Router`. A command or event handler can send, publish, query, schedule and cancel through it without injecting a router. Each message still goes to the transport its type is routed to, so Direct, Azure Service Bus and RabbitMQ routes can be mixed freely.
- `IQueryContext` can only run other queries, because answering a query shouldn't change anything.

Commands don't return a result, which keeps their handlers the same whether a command is handled directly or sent over a broker.

**Cancellation.** Direct passes the caller’s token to the handler. Handlers should observe it and pass it to asynchronous operations. Broker handlers receive a local token from the receiver. Cancelling a remote `QueryAsync` stops the caller waiting and raises `OperationCanceledException`. The remote handler may still finish. [Saga cancellation](src/Late4dTrain.Route66.Sagas/README.md#what-a-terminal-call-commits) is a separate business decision.

```csharp
public class CreateDinnerHandler : ICommandHandler<CreateDinner>
{
    public async Task HandleAsync(IMessageContext<CreateDinner> context, CancellationToken cancellationToken = default)
    {
        // create the dinner…
        await context.PublishAsync(new DinnerCreated(context.Message.DinnerId), cancellationToken);
    }
}

public class GetDinnerHandler : IQueryHandler<GetDinner, DinnerDetails>
{
    public Task<DinnerDetails> HandleAsync(IQueryContext<GetDinner> context, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new DinnerDetails(context.Query.DinnerId, "direct"));
    }
}

public class DinnerCreatedAuditHandler : IEventHandler<DinnerCreated>
{
    public Task HandleAsync(IMessageContext<DinnerCreated> context, CancellationToken cancellationToken = default)
    {
        // audit log, keyed by context.CorrelationId
        return Task.CompletedTask;
    }
}
```

---

## Registration

Direct keeps `Receive<TMessage>()` for local routes and handler registration. Pair `WithHandler<THandler>()` only with `Receive`; it registers the selected handler as transient. `Send<TCommand>()`, `Publish<TEvent>()`, and `Query<TQuery>()` declare route intent, while `ScheduleSend<TCommand>()` and `SchedulePublish<TEvent>()` make scheduled intent visible. These operation declarations do not register handlers. `ScheduleSend` and `Send` share one command route; `SchedulePublish` and `Publish` share one event route, so either route supports immediate and scheduled dispatch. A saga mapping already registers its own handler adapter, so its Direct route uses `Receive<T>()` without `WithHandler`.

```csharp
services.AddRoute66(route66 =>
  route66.UseDirect(direct =>
  {
      direct.Receive<CreateDinner>().WithHandler<CreateDinnerHandler>();
      direct.Receive<GetDinner>().WithHandler<GetDinnerHandler>();
      // Both handlers receive every DinnerCreated event in this process.
      direct.Receive<DinnerCreated>()
          .WithHandler<DinnerCreatedAuditHandler>()
          .WithHandler<DinnerCreatedProjectionHandler>();

      direct.Send<CreateDinner>();
      direct.ScheduleSend<CreateDinner>();
      direct.Query<GetDinner>();
      direct.Publish<DinnerCreated>();
      direct.SchedulePublish<DinnerCreated>();
  }));
```

Broker receives use `WithHandler` before their source methods: `serviceBus.Receive<CreateDinner>().WithHandler<CreateDinnerHandler>().From("orders")`, or `rabbitMq.Receive<CreateDinner>().WithHandler<CreateDinnerHandler>().From("orders")`. Broker receives declare incoming messages; their outgoing routes use `Send`, `Publish`, and `Query` with explicit destinations.

Direct and unnamed receivers use the application's shared handler collection. Choosing a transport alone leaves a handler in that collection. Use [named event endpoints](#named-event-endpoints) to isolate independent subscribers. Automatic registration adds the same typed handler once per group. Distinct command or query handlers still fail the exactly-one check.

### 1. Add handlers to the DI container

For custom lifetimes, factories, decorators, or configuration-only receive routes, register handlers directly in DI. Register command and query handlers before calling `AddRoute66`, which checks that each has exactly one once its configuration has finished, so the order of the `Use…` calls inside it doesn't matter. Event handlers are resolved when the event is published, so they can be registered at any point.

Each dispatch attempt resolves its handlers in a fresh DI scope. Subscribers in one event group share one `IMessageContext` and scoped dependencies such as a `DbContext`. Direct and unnamed broker routes use the global group. Each [named event endpoint](#named-event-endpoints) uses its own keyed group.

**What counts as a handler.** The check looks for registrations whose service type is exactly the closed handler interface, so a few otherwise reasonable registrations don't count:

| Registration | Counts | What happens |
|---|---|---|
| `AddTransient<ICommandHandler<CreateDinner>, CreateDinnerHandler>()` | Yes | The normal case; any lifetime works |
| `AddTransient<CreateDinnerHandler>()` | No | `No command handler registered for command type …` at `AddRoute66` |
| `AddTransient(typeof(ICommandHandler<>), typeof(Handler<>))` | No | Open generics aren't matched: same error |
| The same handler registered twice | Counts twice | `Multiple command handlers registered…` at `AddRoute66`. For an *event*, nothing complains and the handler runs twice per publish. |
| `AddKeyedTransient<ICommandHandler<CreateDinner>, …>("k")` | No | Dispatch uses unkeyed services. Register an unkeyed handler as well or registration fails. |

```csharp
// Commands — exactly one handler required
services.AddTransient<ICommandHandler<CreateDinner>, CreateDinnerHandler>();

// Queries — exactly one handler required
services.AddTransient<IQueryHandler<GetDinner, DinnerDetails>, GetDinnerHandler>();

// Events — zero or more handlers allowed
services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedAuditHandler>();
services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedProjectionHandler>();
```

### 2. Configure Route66 with Direct routing

```csharp
services.AddRoute66(options =>
{
    options.UseDirect(direct =>
    {
        direct.Send<CreateDinner>();
        direct.Query<GetDinner>();
        direct.Publish<DinnerCreated>();
    });
});
```

### 3. Inject the routers and dispatch messages

```csharp
// Commands
var commandRouter = serviceProvider.GetRequiredService<ICommandRouter>();
await commandRouter.SendAsync(new CreateDinner(Guid.NewGuid()));

// Queries
var queryRouter = serviceProvider.GetRequiredService<IQueryRouter>();
DinnerDetails details = await queryRouter.QueryAsync<GetDinner, DinnerDetails>(new GetDinner(Guid.NewGuid()));

// Events
var eventRouter = serviceProvider.GetRequiredService<IEventRouter>();
await eventRouter.PublishAsync(new DinnerCreated(Guid.NewGuid()));
```

`IRoute66Router` combines all three interfaces and can be injected when a single dependency is preferred.

### What `AddRoute66` registers

| Service | Lifetime | Notes |
|---|---|---|
| `IRoute66Router`, `ICommandRouter`, `IEventRouter`, `IQueryRouter` | Singleton | All four resolve to the same `Route66Router` |
| `HandlerRunner` | Singleton | Runs a message's handlers in a scope of their own |
| `MessageEnvelopeFactory` | Singleton | Builds the CloudEvent for broker transports |
| `Route66Metrics` | Singleton | One set of instruments per service provider |
| Each transport's connections, senders and receive loops | Singleton | See the transport guides |
| Your handlers and sagas | Whatever you registered | Resolved from a new scope per attempt |
| Selected execution policy and session accessors | Scoped | One ordinary command or the entire ordered event group |
| Feature stores and hosted services | Singleton | One store per enabled feature. A host starts the background workers. |

The routers are safe to use from several threads at once, and can be injected into singletons and hosted services. Each completed registration snapshots the routes, naming and recovery settings for providers built from that collection. A transport factory runs when the provider first resolves the router. Earlier providers keep their own settings even if a later `AddRoute66` call changes the application source.

**Calling `AddRoute66` more than once** adds to the same router. Each call rechecks the command and query handler counts for all registered local and receive routes. An additional event subscriber is valid. A second command handler, including a saga adapter, fails registration.

---

## Combining transports

Declare each Direct outgoing route with `Send<T>()`, `Publish<T>()`, or `Query<T>()`. This keeps messages intended for a broker out of the Direct route set in mixed setups.

Every transport adds its routes to one shared `Route66Router`, so transports can be mixed freely. `ICommandRouter`, `IEventRouter`, `IQueryRouter` and `IRoute66Router` all resolve to that router, which dispatches each message type to the transport it was routed to:

```csharp
services.AddRoute66(options =>
{
    options.UseDirect(direct =>
    {
        direct.Send<CreateDinner>();
    });

    options.UseAzureServiceBus(connectionString, serviceBus =>
    {
        serviceBus.Send<MakeDinner>().To("make-dinner");
        serviceBus.Publish<DinnerIsReady>().To("dinner-is-ready");
    });
});
```

Calling `AddRoute66` more than once adds to the same router. Each message type can be routed by exactly one transport. Transports are created once, the first time the router is resolved.

Azure Service Bus serializes messages with System.Text.Json by default; set `serviceBus.Serializer` to use any other `IMessageSerializer`. Messages go out as CloudEvents; see [Message format](#message-format-cloudevents). All Service Bus options are in the [Azure Service Bus guide](src/Late4dTrain.Route66.AzureServiceBus/README.md).

### RabbitMQ

```csharp
services.AddRoute66(options =>
{
    options.UseRabbitMq(rabbitMqConnectionString, rabbitMq =>
    {
        rabbitMq.Send<MakeDinner>().To("make-dinner");                          // queue
        rabbitMq.Publish<DinnerIsReady>().To("dinner-events", "dinner.ready");  // exchange, optional routing key
    });
});
```

- **Commands** are published through the default exchange straight to the named queue, as mandatory messages: if no queue receives the command, `SendAsync` throws `PublishException` (with `IsReturn` set) instead of the broker dropping it.
- **Events** allow zero subscribers by default. Use `rabbitMq.Publish<DinnerIsReady>().RequireRoute().To("dinner-events", "dinner.ready")` to request a mandatory publish. A return fails the publish and leaves committed outbox work pending. A confirmation alone cannot prove that every intended subscriber has a matching binding.
- Publisher confirms are on, so `SendAsync`/`PublishAsync` complete only once the broker has accepted the message. Messages are persistent and go out as CloudEvents; see [Message format](#message-format-cloudevents).
- The connection opens on the first send, one per connection string, and is closed when the container is disposed. Each publish uses its own channel.
- Route66 doesn't declare queues, exchanges or bindings unless you ask it to with `EnsureCreated()`; see [Creating queues, topics and subscriptions](#creating-queues-topics-and-subscriptions).
- Set `rabbitMq.Serializer` to replace the default System.Text.Json serializer.

All RabbitMQ options are in the [RabbitMQ guide](src/Late4dTrain.Route66.RabbitMq/README.md).

The [RabbitMQ test guide](src/Late4dTrain.Route66.RabbitMq.Tests/README.md) covers running against an isolated broker. The scheduling test requires RabbitMQ 4.4 or later.

---

## Configuration: appsettings.json and environment variables

Use `IConfiguration` for supported routes and settings. Register handlers, sagas, custom serializers and custom stores in code. The example assumes the application has registered its command and query handlers, a distributed cache and the contracts assembly. Supply `Route66__AzureServiceBus__ConnectionString` and `Route66__Sagas__Store__ConnectionString` privately through the environment or another configuration provider.

```csharp
builder.Services.AddRoute66(builder.Configuration.GetSection("Route66"), route66 =>
{
    route66.UseDirect();
    route66.UseAzureServiceBus();                       // settings and routes from Route66:AzureServiceBus
    route66.UseSagas(sagas =>
    {
        sagas.UseSqlServerStore();                      // from Route66:Sagas:Store
        sagas.Add<CheckoutSaga, CheckoutState>()        // sagas are always defined in code
            .StartsWith<OrderPlaced>(message => message.OrderId);
    });
});
```

```json
{
  "Route66": {
    "Source": "https://late4dtrain.com/dinners",
    "MessageTypePrefix": "com.late4dtrain",
    "RememberHandledMessagesFor": "01:00:00",
    "MessageTypeAssemblies": [ "Late4dTrain.Dinners.Contracts" ],
    "Direct": {
      "MessageTypes": [ "com.late4dtrain.get_menu" ]
    },
    "AzureServiceBus": {
      "MaxConcurrentMessages": 4,
      "EnsureCreated": true,
      "AnswerQueue": "dinners-answers",
      "QueryTimeout": "00:00:10",
      "Send":    [ { "MessageType": "com.late4dtrain.make_dinner", "Queue": "make-dinner" } ],
      "Publish": [ { "MessageType": "com.late4dtrain.dinner_is_ready", "Topic": "dinner-events" } ],
      "Query":   [ { "MessageType": "com.late4dtrain.get_stock", "Queue": "stock-queries" } ],
      "Receive": [
        { "MessageType": "com.late4dtrain.make_dinner", "Queue": "make-dinner" },
        { "MessageType": "com.late4dtrain.order_placed", "Topic": "order-events", "Subscription": "kitchen" }
      ]
    },
    "Sagas": {
      "HandledMessageIdsToKeep": 100,
      "Store": { "TableName": "Sagas", "EnsureCreated": true }
    }
  }
}
```

For instance, configure the message prefix and first Service Bus send route with these environment variables. Use `__` between sections and zero-based list indexes.

```sh
Route66__MessageTypePrefix=com.late4dtrain
Route66__AzureServiceBus__Send__0__MessageType=com.late4dtrain.make_dinner
Route66__AzureServiceBus__Send__0__Queue=make-dinner
```

### Naming messages in configuration

A route's `MessageType` is the message's name on the wire: its CloudEvents `type`. That's its `[MessageType]` name, or the `MessageTypePrefix` and its class name in snake_case, or its full .NET name; see [Naming message types](#naming-message-types). The type also has to be one of these:
- a type with a handler registered (always the case for a message the application receives);
- a type in the entry assembly;
- a type in an assembly listed in `MessageTypeAssemblies`, or added in code with `route66.AddMessageTypesFrom(assembly)`. That's usually the shared contracts assembly holding the messages the application only sends.

**When names are resolved:** configured routes are resolved once `AddRoute66`'s callback has finished, so the `MessageTypePrefix` applies wherever it's set.

**Bad names:** a name that matches no type, or more than one, stops the application at startup, naming the setting.

### Settings

| Section | Settings | Same as in code |
|---|---|---|
| `Route66` | `Source`, `MessageTypePrefix`, `RememberHandledMessagesFor` (a `TimeSpan`, such as `01:00:00`), `MessageTypeAssemblies` | `Source`, `MessageTypePrefix`, `RememberHandledMessages(…)`, `AddMessageTypesFrom(…)` |
| `Route66:Recoverability` | `Enabled`, `MaxRetries`, `InitialDelay`, `MaxDelay`, `BackoffMultiplier`, `JitterRatio`, `OnExhaustion` | [`UseRecoverability(…)`](#handler-retries-and-recoverability) |
| `Route66:Recovery` | `MaxAttempts`, `MaxAge`, `InitialDelay`, `MaxDelay`, `BackoffMultiplier`, `JitterRatio`, `Retention`, `LeaseDuration`, `PollInterval`, `BatchSize`, `MaxBodyBytes`, `EnsureCreated` | [`UseRecovery(…)`](src/Late4dTrain.Route66.Recovery.Extensions.Microsoft.DependencyInjection/README.md) |
| `Route66:Direct` | `MessageTypes`: names | `Send<T>()`, `Publish<T>()`, or `Query<T>()` for code-based routes |
| `Route66:AzureServiceBus` | `ConnectionString` (required), `MaxConcurrentMessages`, `PrefetchCount`, `Capacity`, `AnswerQueue`, `QueryTimeout`, `QueryLimits`, `StrictReplies`, `EnsureCreated`. Send and query routes use `MessageType` and `Queue`. Publish routes use `MessageType` and `Topic`. Receive routes use `MessageType`, optional `RequireHandler` for events and either `Queue` or both `Topic` and `Subscription` (queues only for queries). Commands and events support `RecoveryEndpoint` and `ImportDeadLetters`. | [Azure Service Bus guide](src/Late4dTrain.Route66.AzureServiceBus/README.md#configuration) |
| `Route66:RabbitMq` | `ConnectionString` (required), `MaxConcurrentMessages`, `PrefetchCount`, `Capacity`, `PublisherPool`, `QueryTimeout`, `QueryLimits`, `StrictReplies`, `EnsureCreated`. Send and query routes use `MessageType` and `Queue`. Publish routes use `MessageType`, `Exchange`, `RoutingKey` and optional `RequireRoute`. Receive routes use `MessageType`, `Queue`, optional `RequireHandler` for events and `BoundTo` entries containing `Exchange` and `BindingKey`. Commands and events support `RecoveryEndpoint` and `DeadLetterQueue`. | [RabbitMQ guide](src/Late4dTrain.Route66.RabbitMq/README.md#configuration) |
| `Route66:Sagas` | `UnsentMessageResendInterval`, `HandledMessageIdsToKeep`, `Store` | [Saga settings](src/Late4dTrain.Route66.Sagas/README.md#configuration) |
| `Route66:Inbox` | `CleanupInterval`, `Retention`, `BatchSize`, `Cleanup`, `Store` | [`UseInbox`](src/Late4dTrain.Route66.Inbox.Extensions.Microsoft.DependencyInjection/README.md) |
| `Route66:Outbox` | `ProducerOnly`, `EnableProducers`, `PollInterval`, `RetryDelay`, `MaxDeliveryAttempts`, `MaxDeliveryAge`, `DeliveryTimeout`, `LeaseDuration`, `Retention`, `BatchSize`, `Cleanup`, `Store` | [`UseOutbox`](src/Late4dTrain.Route66.Outbox.Extensions.Microsoft.DependencyInjection/README.md) |
| `Route66:<Feature>:Store` | `ConnectionString`, `EnsureCreated` and provider-specific names | [Store settings](#store-registration-and-configuration) |

### Rules

Connect each section to a registration in code. A section on its own never activates a provider.

| Method | Reads |
|---|---|
| `UseAzureServiceBus()` | `AzureServiceBus` |
| `UseRabbitMq()` | `RabbitMq` |
| `UseDirect()` | `Direct` |
| `UseSagas(…)`, `UseInbox(…)`, `UseOutbox(…)`, `UseRecovery(…)` | Feature-level settings under `Sagas`, `Inbox`, `Outbox` or `Recovery` |
| `Use…Store()` with no connection argument | The selected feature's `Store` subsection, followed by any options callback |

`UseAzureServiceBus(connectionString, …)`, `UseRabbitMq(connectionString, …)` and `UseSqlServerStore(connectionString, …)` are configured in code only. For a second namespace or broker, pass a section of your own, such as `route66.UseRabbitMq(configuration.GetSection("Route66:BillingRabbitMq"))`.

**Code comes second:**
- **Settings:** each method's callback runs after its settings are read, so code can change them.
- **Routes:** code's routes are added to configuration's. A message routed by both fails at startup, as two routes for one message always do.

**Mistakes fail at startup:** a misspelt or missing setting stops the application, naming the setting's path, such as `Route66:AzureServiceBus:Sned isn't a setting Route66 knows`.

The root check ignores unknown subsections. If you misspell `Route66:AzureServiceBus`, `UseAzureServiceBus()` reports the missing `Route66:AzureServiceBus:ConnectionString`. Each enabled transport validates its own settings.

Complete `Receive<T>().WithHandler<THandler>().From(...)` inside the RabbitMQ or Service Bus callback. Each transport copies the handler declarations and receive routes together when the callback returns. A later `From(...)` on a retained builder cannot complete a missing source.

**What stays in code:** handlers, saga definitions, serializers, and stores of your own.

**When values are read:** once, at startup. Editing `appsettings.json` while the application runs changes nothing until it restarts.

**Secrets:** keep connection strings out of `appsettings.json` in source control. Use environment variables, user secrets or Key Vault; configuration sources combine, so only the secret needs to live there.

## Capacity and batching

All performance options are opt-in. Existing command, event, query and scheduling interfaces stay unchanged. Start with [measurements on the target workload](perf/README.md) and use the [sizing guide](perf/tuning.md) to set a local budget for each active destination.

### Publisher admission

Set `Capacity` inside `UseRabbitMq` or `UseAzureServiceBus`. Both read the same nested keys from configuration. Omit the object to disable admission control.

```csharp
using Late4dTrain.Route66.Capacity;

broker.Capacity = new BrokerCapacityOptions
{
    MaxInFlight = 8,
    QueueLimit = 16,
    AdmissionTimeout = TimeSpan.FromSeconds(1),
    RatePerSecond = 200,
    Burst = 50,
    FailureThreshold = 5,
    FailureWindow = TimeSpan.FromSeconds(30),
    BreakDuration = TimeSpan.FromSeconds(10),
    JitterFraction = 0.2
};
broker.PrefetchCount = 8;
```

Within one registration, a queue or topic shares its budget across contracts. RabbitMQ addresses event publications by exchange and routing key. Each replica and separately configured budget adds capacity. The defaults for a configured gate are 16 in flight, 64 queued and a five-second wait. Both rate and burst default to zero, which disables the token bucket. Set both to positive values to enable it. A batch occupies one slot and consumes one token per item. The burst must accommodate the largest batch. Include SDK retry time and the channel rental timeout in the overall caller deadline.

Admission waits in FIFO order before serialization. `BrokerOverloadedException.Reason` distinguishes `queue_full`, `timeout`, `batch_too_large`, `circuit_open` and RabbitMQ `channel-timeout`. The default breaker opens after five classified transient broker failures in 30 seconds. After 10 seconds plus up to 20% jitter it admits one probe. A confirmed probe restores one slot, then each success restores one more. Local validation, caller cancellation, business errors and missing routes do not count toward the threshold. Use [durable recovery](#durable-broker-recovery) for retries that must survive a restart.

Prefetch is independent of handler concurrency. RabbitMQ defaults to the concurrency setting and accepts 1–65,535. Service Bus defaults to zero and accepts 0–65,535. If overload escapes a handler, the receiver drains and pauses before attempting to resume after at least five seconds, allowing a longer remaining circuit cooldown reported by `RetryAfter`. A manual pause or stop takes precedence, cancels any automatic restart and waits for the drain. Each delivery still uses its own handler scope and settlement.

### Immediate batches

Resolve `IBatchRouter` from DI or use `Route66Router` directly. Supply one contract on one broker route. Use `SendBatchAsync` for commands or `PublishBatchAsync` for events. Direct, transports without `IBatchTransport`, handlers, restored single-message scopes and active outgoing capture reject these calls. Use ordinary sends inside a transactional handler, producer operation or saga.

```csharp
using Late4dTrain.Route66.Batching;

var router = services.GetRequiredService<IBatchRouter>();
var items = orders.Select(order => new BatchItem<AcceptOrder>(order)).ToArray();
IReadOnlyList<BatchOutcome> results;
try
{
    results = await router.SendBatchAsync(items, new BatchLimits(50, 256 * 1024), token);
}
catch (BatchCanceledException cancelled)
{
    results = cancelled.Outcomes;
    // Persist or reconcile the outcomes before propagating cancellation.
    await SaveProgressAsync(results);
    throw;
}
await SaveProgressAsync(results);
```

Here `SaveProgressAsync` is application code. Keep each item and its metadata for reconciliation. A new item generates its ID at construction unless given explicit `MessageMetadata`. The default call permits 100 items and 1 MiB encoded, with hard limits of 1,000 items and 16 MiB. Duplicate IDs, invalid metadata and oversized groups fail before any publication. A nested conversation or temporary suppression of outgoing capture cannot bypass the top-level restriction. An SDK batch can have a lower limit. Service Bus splits on size, partition or session boundaries. RabbitMQ leases one channel and awaits each publisher confirm, including mandatory returns.

| Status | Meaning and next action |
|---|---|
| `Confirmed` | The broker confirmed the send. Consumer completion is separate. Preserve this checkpoint. |
| `Failed` | The broker rejected the item. Repair the cause before retrying. |
| `Unknown` | The broker may have accepted it. Reconcile or replay with the same ID and idempotent handlers. |
| `Unattempted` | The sender stopped before attempting this item. Preserve order when resuming. |

Every outcome includes the original index, metadata and ID. Inspect `Error` on interrupted items. A call is non-atomic. Cancellation before a send propagates normally. After progress, `BatchCanceledException.Outcomes` preserves the confirmed prefix. Other transport errors after progress return indexed outcomes. For RabbitMQ channel reuse, see [the publisher pool](src/Late4dTrain.Route66.RabbitMq/README.md).

### Receipt cleanup

Set `Cleanup` on Inbox or Outbox options, or bind it under the corresponding feature section. Omitting it keeps one page per sweep. These settings apply only to hosted workers.

| Setting | Default when enabled | Behaviour |
|---|---|---|
| `PageSize` | 1,000 | Maximum completed, expired receipts per page, from 1 to 10,000. |
| `MaxPages` | 5 | Stop at this many pages (1–1,000) or after a short page. Yield between full pages. |
| `TimeBudget` | 2 seconds | One shared deadline across the pass. A slow first page that times out triggers backoff. |
| `JitterFraction` | 0.1 | Stagger the start by up to this fraction of the worker interval. Set zero for deterministic scheduling. |
| `FailureBackoff` | 30 seconds | Cool down purge work after errors. Outbox dispatch keeps polling. |

Outbox processes due sends first. A full claim sweep permits just one cleanup page. At most one purge pass runs per worker, and a slow page cannot block the next dispatch sweep. Manual `InboxMaintenance.PurgeAsync` and `OutboxDispatcher.DrainAsync` retain one page of `BatchSize`. Retention still starts after completion. Monitor expired count and oldest age, purge throughput and page duration before shortening the interval. See the [PostgreSQL trial](perf/results/README.md) for an example with 50 receipts per second.

## Scheduling

Commands and events can be scheduled for later delivery through the same routers, either after a delay or at a point in time:

```csharp
await commandRouter.ScheduleSendAsync(new SendReminder(dinnerId), TimeSpan.FromHours(1));
await commandRouter.ScheduleSendAsync(new SendReminder(dinnerId), dinner.StartsAt.AddHours(-2));

await eventRouter.SchedulePublishAsync(new DinnerIsReady(dinnerId), TimeSpan.FromMinutes(30));
```

- The task completes once the transport has accepted the message for later delivery, not when it has been handled.
- A time that has already passed delivers the message straight away. A negative delay throws `ArgumentOutOfRangeException`.
- A scheduled message takes the same route as an immediate one: the same transport, queue, topic or exchange.
- Queries can't be scheduled, because their caller waits for the result.
- Delays are measured with the `TimeProvider` registered in the container, or the system clock if there is none. In tests, register a `FakeTimeProvider` to move time on by hand.

Each transport holds the message until its time differently:

| Transport | How the message waits | Survives a restart | Requirements |
|---|---|---|---|
| [Direct](src/Late4dTrain.Route66.Direct/README.md#scheduling) | In the application's memory | No: messages still waiting at shutdown are dropped | None |
| [Azure Service Bus](src/Late4dTrain.Route66.AzureServiceBus/README.md#scheduling) | Service Bus scheduled messages | Yes | None; queues and topics both work |
| [RabbitMQ](src/Late4dTrain.Route66.RabbitMq/README.md#scheduling) | Delayed delivery in quorum queues | Yes | RabbitMQ 4.4 or later, and quorum queues. Other queue types deliver the message immediately. |

### Cancelling a scheduled message

Scheduling returns a `ScheduledMessage`. Store its `Id` with your own data, because cancelling usually happens later, from another request, instance or process:

```csharp
ScheduledMessage reminder = await commandRouter.ScheduleSendAsync(new SendReminder(reservation.Id), reservation.StartsAt.AddHours(-2));
reservation.ReminderId = reminder.Id;

// Later, when the reservation is cancelled:
bool withdrawn = await commandRouter.CancelScheduledSendAsync<SendReminder>(reservation.ReminderId);
```

`CancelScheduledPublishAsync<TEvent>` does the same for events. The type argument picks the route, the same way `SendAsync` does.

Cancelling is best effort. It returns `true` if the message was withdrawn before delivery. It returns `false` if the message was already delivered, the ID isn't known, or the transport can't withdraw scheduled messages. It doesn't throw in those cases, so moving a message type to another transport never breaks the code that cancels it.

| Transport | Can withdraw a scheduled message | The `Id` is |
|---|---|---|
| Direct | Yes, until its handlers start | A GUID known only to the running application |
| Azure Service Bus | Yes, while Service Bus still holds it | Its Service Bus sequence number |
| RabbitMQ | No; always returns `false` | Its `message_id` |

**Handlers must still check that their work is needed.** Cancelling can't be relied on for correctness:
- It is impossible on RabbitMQ.
- On Service Bus, a cancel that arrives while the message is being enqueued may not stop it.
- Direct messages are lost on restart anyway.

So a handler for a scheduled message should check the current state when it runs, and do nothing if the work is no longer needed:

```csharp
public async Task HandleAsync(IMessageContext<SendReminder> context, CancellationToken cancellationToken = default)
{
    var reservation = await _reservations.FindAsync(context.Message.ReservationId, cancellationToken);
    if (reservation is null || reservation.IsCancelled)
    {
        return;   // no longer needed; nothing to do
    }

    await _notifications.SendReminderAsync(reservation, cancellationToken);
}
```

---

## Receiving from brokers

The send and receive routes belong to the applications that send and receive the message. A scheduled send or publish uses the same outgoing route and arrives at the same receiver as an immediate one.

### Send a command, now or later

The ordering API sends `MakeDinner` to the kitchen's queue and can schedule the same command through that route:

```csharp
services.AddRoute66(options =>
{
    options.UseAzureServiceBus(connectionString, serviceBus =>
        serviceBus.Send<MakeDinner>().To("make-dinner"));
});

await commandRouter.SendAsync(new MakeDinner(dinnerId));
await commandRouter.ScheduleSendAsync(new MakeDinner(nextDinnerId), TimeSpan.FromMinutes(5));
```

The kitchen is a separate application, with its own receive route:

```csharp
services.AddRoute66(options =>
    options.UseAzureServiceBus(connectionString, serviceBus =>
        serviceBus.Receive<MakeDinner>().WithHandler<CookDinnerHandler>().From("make-dinner")));
```

### Publish an event to multiple applications

The kitchen publishes `DinnerIsReady` to a topic. Immediate and scheduled publications use this same topic route:

```csharp
services.AddRoute66(options =>
    options.UseAzureServiceBus(connectionString, serviceBus =>
        serviceBus.Publish<DinnerIsReady>().To("dinner-events")));

await eventRouter.PublishAsync(dinnerIsReady);
await eventRouter.SchedulePublishAsync(laterDinnerIsReady, TimeSpan.FromMinutes(5));
```

Each independent application gets its own subscription. These examples are separate projects or services; each subscription receives a copy of every published event:

```csharp
// Order board service
services.AddRoute66(options =>
    options.UseAzureServiceBus(connectionString, serviceBus =>
        serviceBus.Receive<DinnerIsReady>().WithHandler<OrderBoardProjection>()
            .From("dinner-events", "order-board")));

// Notifications service or pod
services.AddRoute66(options =>
    options.UseAzureServiceBus(connectionString, serviceBus =>
        serviceBus.Receive<DinnerIsReady>().WithHandler<DinnerReadyNotifier>()
            .From("dinner-events", "notifications")));
```

An application handles broker messages with the same handler interfaces it uses for Direct messages. The receive route selects the queue or subscription; event handlers registered for that message run when a copy arrives.

- A received command needs exactly one `ICommandHandler`, checked during `AddRoute66`. An event goes to all `IEventHandler` instances in its selected group. A query needs exactly one `IQueryHandler`, and its answer goes back to the application that asked. See [Queries over brokers](#queries-over-brokers).
- **Same handler path** — Brokered messages and Direct dispatch share the handler pipeline. Each attempt has its own DI scope and context. The message’s `id`, `correlationid` and `causationid` come from the CloudEvent and preserve the conversation across the broker.
- **Type names:** each message's CloudEvents `type` picks the .NET type, using the same naming rules as sending (see [Naming message types](#naming-message-types)). A queue only accepts the types configured to be received from it.
- **Hosting:** a hosted service starts receiving when the host starts and stops when it stops, after the messages being handled have finished. Run the application on the .NET Generic Host (or ASP.NET Core) to receive.
- **Concurrency:** each queue or subscription handles one message at a time unless `MaxConcurrentMessages` is raised on the transport's options.

### Named event endpoints

Use separate queues or subscriptions when two effects need independent retries in one host. In this example a database outage delays the order board while the notification handler continues. The board uses a PostgreSQL inbox and recovery store. The notification handler is responsible for making its own effect idempotent.

```csharp
services.AddRoute66(routes =>
{
    routes.Source = new Uri("urn:restaurant:api");
    routes.UseRecovery(o => o.UsePostgreSqlStore(database));
    routes.UseInbox(o =>
    {
        o.For<DinnerIsReady>("order-board");
        o.UsePostgreSqlStore(database);
    });
    routes.EventContract<DinnerIsReady>("order-board", c =>
    {
        c.Alias("dinner.ready.v1");
        c.StrictIdentity = true;
        c.Validate(e => e.DinnerId != Guid.Empty);
    });
    routes.UseRecoverability<DinnerIsReady>("order-board", p => p.MaxRetries = 1);
    routes.UseRabbitMq(broker, bus =>
    {
        bus.Receive<DinnerIsReady>().Endpoint("order-board").WithHandler<BoardHandler>()
            .RequireHandler().DurableRetry("order-board").From("board").BoundTo("dinners", "ready");
        bus.Receive<DinnerIsReady>().Endpoint("notifications").WithHandler<NotifyHandler>()
            .RequireHandler().From("notifications").BoundTo("dinners", "ready");
    });
});
```

Provision both stores and broker bindings before starting the application. Use the same case-sensitive name across replicas. One name selects one physical event receiver, even across transports. A named group can contain several handlers and event types. Group members retry together in registration order. The cache, [ordinary receipts](src/Late4dTrain.Route66.Inbox/README.md#isolate-event-subscribers), duplicate recovery and [saga mappings](src/Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/README.md#join-a-named-event-endpoint) all select the same group. One outgoing route per operation and contract still applies.

For a rollout, deploy [readers and conversion rules](src/Late4dTrain.Route66.Core/README.md#event-contracts-and-metadata) first. Check the [broker manifest](build/broker-routes.md), then enable writers. Drain unnamed work or explicitly reconcile each receipt before switching to a named endpoint. A shared historical receipt cannot prove which independent consumers completed. Preserve the original producer source and ID, consumer source, recovery ID and physical binding for retained retries. See [outbox mappings](src/Late4dTrain.Route66.Outbox/README.md#replay-a-retired-contract) and [saga upgrades](src/Late4dTrain.Route66.Sagas/README.md#upgrade-saved-messages-and-deadlines) for saved work.

Use [Service Bus event sessions](src/Late4dTrain.Route66.AzureServiceBus/README.md#event-sessions) or [RabbitMQ partitions](src/Late4dTrain.Route66.RabbitMq/README.md#named-event-subscribers) for per-key delivery. Protect the [projection sequence](src/Late4dTrain.Route66.Inbox/README.md#apply-versions-in-order) inside its transaction. The [broker demos](demo/README.md#one-event-two-independent-subscribers) exercise a delayed order board and independent notifications.

### Require an event handler on a broker receiver

If a deployment must process every event on a queue or subscription, call `RequireHandler()` before `From(...)`. This works with `WithHandler`, a saga mapping or a separate DI registration. The equivalent receive setting is `"RequireHandler": true`.

```csharp
serviceBus.Receive<DinnerIsReady>().RequireHandler().WithHandler<OrderBoardProjection>()
    .From("dinner-events", "order-board");
rabbitMq.Receive<DinnerIsReady>().RequireHandler().From("order-board-events");
```

Each transport checks all its required registrations before starting its first receiver. Manually started loops perform the same check. This checks the final provider without creating a handler. An absent registration raises `RequiredHandlerUnavailableException`. An unnamed route checks unkeyed services. Named routes require the exact endpoint key. Declarations for the same event on the same endpoint must agree.

If DI cannot supply the required handlers during delivery, Route66 pauses that receiver and returns fresh work to the broker. Repair the registration before restarting. The fault bypasses local handler retries. A committed duplicate can still recover pending sends. Optional events retain their existing behaviour, including acknowledgement with no local subscribers. Monitor `route66.unhandled_events` to detect unexpected gaps. Direct dispatch is unchanged.

Check the broker topology separately. The [deployment verifier](build/broker-routes.md) compares a manifest with the queues, exchanges, bindings, topics, subscriptions and type filters in the deployment. Version 2 also checks queue durability, type, configured dead-letter routing, Service Bus identities and session settings. Validate a sanitised snapshot before enabling publishers. One matching queue can satisfy a mandatory RabbitMQ publish even when a second required binding is missing.

### Delivery outcomes

The following table describes the default behavior. See [handler retries and recoverability](#handler-retries-and-recoverability) for configurable backoff and failure actions.

| Outcome | Azure Service Bus | RabbitMQ |
|---|---|---|
| Handled | Completed | Acknowledged |
| A query succeeds, or its handler throws an ordinary exception | The answer or failure is sent back; then completed | The answer or failure is sent back; then acknowledged |
| Can never be handled: not a CloudEvent, an unknown type, a different content type, or data that can't be read | Dead-lettered, reason `Route66.Rejected`, with the cause as its description | Rejected without requeue: dead-lettered if the queue has a dead-letter exchange, dropped otherwise |
| A command's or event's handler throws | Abandoned, so it is delivered again; Service Bus dead-letters it after the queue's `MaxDeliveryCount` | Returned to the queue; a quorum queue dead-letters or drops it after its delivery limit |
| A handler throws `DeadLetterMessageException` | Dead-lettered immediately, with the exception message as the description | Rejected without requeue. RabbitMQ dead-letters it if the queue has a dead-letter exchange and drops it otherwise. |

When a message can't succeed if retried, throw `DeadLetterMessageException` from its handler:

```csharp
using Late4dTrain.Route66.Receiving;

throw new DeadLetterMessageException("This order has already been refunded.");
```

For a permanently rejected query, Route66 tries to send a failure reply. If it cannot create or publish that reply, Route66 logs a warning and still rejects the original delivery. The caller may time out. A failure to send a normal query result or an ordinary handler error still triggers redelivery. Direct dispatch has no broker to settle, so the exception reaches its caller.

### Messages delivered more than once

A broker can redeliver a message after a lost acknowledgement. [Sagas](src/Late4dTrain.Route66.Sagas/README.md#duplicate-delivery) skip steps whose producer source and message ID are still remembered by the active record. Once the record and any separate duplicate protection are gone, a repeated start can create a new saga.

For ordinary handlers, choose a [durable inbox](#standalone-durable-inbox) to protect database writes against concurrent deliveries and restarts. The [outbox](#transactional-outbox-for-ordinary-handlers) also protects outgoing messages. A shared cache provides best-effort duplicate detection for broker deliveries.

**Events shared with sagas.** A committed inbox or outbox receipt skips the ordinary callbacks and saga lifecycle steps. Route66 can retry pending sends from the original delivery in saga registration order. It uses the delivery identity saved with the messages, so a duplicate cancellation cannot cancel a replacement saga at the same key. [Recovery](src/Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) also works after a restart with durable stores.

**Committed duplicates can recover without a readable body.** For commands and events covered by Inbox or Outbox, including unnamed routes, mixed subscriptions and decorated saga handlers, the receiver validates the envelope name and media type first. It checks for a committed receipt and releases the lookup connection before reading the body. On a miss, it reads once across local retries before attempting the atomic reservation. If another replica committed during decoding, that commit wins, even when decoding failed. A fresh unreadable delivery is rejected without consuming its identity. If the last optional subscriber is removed, a read-only lookup can still identify the old receipt. An empty group never reserves a new ID. Cancellation during lookup takes precedence over a duplicate result.

Duplicate recovery uses the original delivery identity, skips decorators and key selectors, and sends only the consecutive matching messages at the head of a pending saga batch. Their message, correlation and causation IDs remain unchanged. The hosted resender can deliver the remaining messages. A failed recovery leaves the ordinary receipt committed.

The following flow shows an enrolled broker event shared by ordinary and saga handlers. It also applies to a saga command behind an ordinary decorator. The ordinary transaction covers the subscriber group. A saga commits its own state and pending sends independently, so a later subscriber failure can leave that saga save intact.

```mermaid
flowchart TD
    A["Validate envelope and resolve handlers"] --> B{"Already committed?"}
    B -->|Yes| R["Recover pending sends for this input"]
    B -->|Unknown| D["Release lookup resources and decode once"]
    D -->|Cancelled| X["Stop without invoking handlers"]
    D -->|Body or saved decode error| E{"Atomic reservation"}
    E -->|Another replica committed| R
    E -->|Won| F{"Valid body?"}
    F -->|No| G["Roll back and reject fresh input"]
    F -->|Yes| H["Invoke handlers in registration order"]
    H -->|Failure| I["Roll back ordinary writes before retry"]
    H -->|Success| J["Commit ordinary writes, receipt and any outgoing batch"]
    J --> K["Release transaction and attempt pending dispatch"]
    R -->|Success| S["Return handled for broker settlement"]
    K --> S
```

**Broker cache selection** depends on the handlers for the delivery.

| Handlers | Behavior with `RememberHandledMessages` |
|---|---|
| Only ordinary handlers protected by the inbox | The inbox receipt decides whether to run them. Route66 bypasses cache reads and writes. |
| Ordinary and saga subscribers sharing an inbox or outbox event | Route66 bypasses the cache so an old entry cannot hide pending work. |
| Only saga adapters, on a contract selected by `UseInbox` or `UseOutbox` | The cache remains active. On a miss, built-in stores check for receipts left by earlier subscribers. A match permits only recovery of pending sends. |
| Other brokered commands and events, including ordinary outbox handlers without sagas | The cache can suppress a repeated delivery. |

For example, register a shared cache on a RabbitMQ receiver.

```csharp
services.AddStackExchangeRedisCache(redis => redis.Configuration = configuration.GetConnectionString("Redis"));
services.AddRoute66(options =>
{
    options.RememberHandledMessages(TimeSpan.FromHours(1));
    options.UseRabbitMq(connectionString, rabbitMq => rabbitMq.Receive<MakeDinner>().From("make-dinner"));
});
```

**For deliveries that use the cache**
- After all handlers succeed, Route66 remembers the producer's CloudEvents `source` and `id` together in the registered `IDistributedCache` for the given time. Named endpoints include their own name in this key. Different producers can reuse the same ID. Messages without a source share the empty source unless strict identity rejects them.
- A cache hit skips handler callbacks and can still trigger recovery of saved saga messages. Route66 logs the hit (event 1003) and counts it in `route66.skipped_messages`. Handlers and logs still see the original message ID.
- **Failed handlers:** a message whose handler failed isn't remembered, so its redelivery runs the handlers again.

**Which cache:**
- **Any `IDistributedCache`:** Redis (`AddStackExchangeRedisCache`), SQL Server (`AddDistributedSqlServerCache`), Cosmos DB, or `AddDistributedMemoryCache()` for a single instance.
- **Shared between instances:** every instance of the application sees the same remembered IDs.
- **Shared between applications:** keys include the application's CloudEvents [source](#setting-the-source), so applications sharing a cache never skip each other's messages. Give each application its own `Source`.
- **Missing cache:** without an `IDistributedCache` registered, the first thing to resolve the store fails with a message saying so. That's a broker receive loop, so it happens when the host starts, not during `AddRoute66`. An application that calls `RememberHandledMessages` but receives from no broker never resolves it, and so never fails.

**How long:** longer than the broker would take to deliver a message again. One hour comfortably covers the usual cases.

**Custom caches.** A custom `IHandledMessageStore` receives an opaque 64-character key derived from the producer’s CloudEvents `source` and `id` in its `messageId` parameter. Store the entire key and scope shared caches by receiving application.

**If the cache can't be reached:** messages are still handled, as they would be without it, and a warning is logged (events 1004 and 1005). A cache outage never stops messages being processed.

**Concurrent deliveries.** Two instances can both start handling the same delivery before either has saved its cache entry. If an effect must happen only once, record a stable business operation key in the same transaction as the change. Different producers may reuse a `MessageId`.

**Queries aren't checked either.** A query delivered again is handled and answered again, because the application that asked is waiting for an answer and a skipped query would never get one.

**Direct dispatch** bypasses the broker cache. Application retries and saga resends can still invoke a handler again.

To keep the IDs somewhere else, register your own `IHandledMessageStore` in place of `RememberHandledMessages`. Don't do both: `RememberHandledMessages` removes any `IHandledMessageStore` already registered, and it runs from configuration (`RememberHandledMessagesFor`) before the `AddRoute66` callback, so a store registered before `AddRoute66` is dropped without a word. Register yours inside the callback, after any configuration has been applied.

## Handler retries and recoverability

Retries are **opt-in**. Without a policy, Route66 runs the handler once per delivery and leaves the existing [transport failure behavior](#receiving-from-brokers) in place. Configure the application that **handles** the message. You can start with a single contract whose effects are safe to repeat.

```csharp
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Recoverability;

services.AddRoute66(routes =>
{
    routes.UseRecoverability<PlaceOrder>(retry =>
    {
        retry.MaxRetries = 3;
        retry.InitialDelay = TimeSpan.FromMilliseconds(200);
        retry.BackoffMultiplier = 2;
        retry.MaxDelay = TimeSpan.FromSeconds(2);
        retry.JitterRatio = 0.25;
        retry.ShouldRetry = error => error is TimeoutException or System.IO.IOException;
        retry.OnExhaustion = RetryExhaustionAction.DeadLetter;
    });

    // Keep the application's handler and transport registrations here or in another AddRoute66 call.
});
```

A timeout in this example permits **four attempts** including the original. Before the three retries, the base delays are 200, 400 and 800 ms. Independent jitter spreads them over 150–250, 300–500 and 600–1,000 ms. Success ends the sequence immediately. A failure outside the predicate stops it immediately.

### Defaults and configuration

Call `routes.UseRecoverability()` for application-wide defaults, or pass `AddRoute66(configuration.GetSection("Route66"), ...)` a `Recoverability` section. The following values are the defaults **when enabled**.

```json
{
  "Route66": {
    "Recoverability": {
      "Enabled": true,
      "MaxRetries": 3,
      "InitialDelay": "00:00:00.100",
      "MaxDelay": "00:00:10",
      "BackoffMultiplier": 2,
      "JitterRatio": 0.2,
      "OnExhaustion": "DeadLetter"
    }
  }
}
```

- `MaxRetries` counts additional attempts and must be nonnegative. Zero applies the final action on the first failure. Set `Enabled` to `false` to use ordinary transport behavior without applying a policy.
- Retry number `n` starts at 1. The base delay is `min(MaxDelay, InitialDelay × BackoffMultiplier^(n - 1))`. Route66 multiplies it by a random factor from `1 - JitterRatio` to `1 + JitterRatio`, then caps the result at `MaxDelay`. Jitter still varies the delay at the cap.
- Use `InitialDelay` of zero for immediate retries. Delays must satisfy `0 ≤ InitialDelay ≤ MaxDelay ≤ 4,294,967,294 ms`. The finite multiplier must be at least 1. A multiplier of 1 and zero jitter give fixed delays. `JitterRatio` must be finite and between 0 and 1.
- `UseRecoverability(options => ...)` can override settings in the same configuration section. Across `AddRoute66` calls the last default wins. Each `UseRecoverability<TMessage>` starts with independent defaults and takes precedence for its exact mapped contract. The last registration of that contract wins. For example, `routes.UseRecoverability<PaymentCaptured>(p => p.Enabled = false)` excludes an event from global retries.
- `ShouldRetry` is a code-only, thread-safe predicate. By default all ordinary handler failures qualify. Returning false or throwing from the predicate treats the original failure as permanent. Explicit `DeadLetterMessageException` and cancellation bypass the policy.

### What happens after failure

The table describes local retry without durable handoff. On an opted-in endpoint, a retryable command or event that exhausts local retries follows [durable broker recovery](#durable-broker-recovery) before settlement. Permanent failures still use the rejection path.

| Dispatch | `DeadLetter` or a permanent failure | `TransportDefault` after exhausting retryable failures |
|---|---|---|
| Direct | The original exception reaches the caller. Scheduled work logs its failure. | Same |
| Service Bus command or event | Dead-letter with `Route66.Rejected` and the last error message | Abandon for broker redelivery |
| RabbitMQ command or event | Reject without requeue. Configure a dead-letter exchange to keep the delivery. | Reject with requeue |
| Brokered query | Attempt a failure reply with the original error type and message, then permanently reject the request | Send a failure reply and complete or acknowledge the request |

Each retry uses a fresh DI scope with the **same message object, ID, correlation and causation**. Treat the payload as immutable. Event fan-out starts from the first subscriber again. A successful subscriber can therefore run more than once. Keep effects idempotent. A saga step already completed in this local dispatch is skipped, even if its terminal record was deleted. A failed saga step reloads state and stays bound to the instance it observed. See [saga consistency](src/Late4dTrain.Route66.Sagas/README.md#consistency).

Retries wait asynchronously **inside one delivery**. They hold a consumer slot and the original broker delivery. Include handling time and delays in Service Bus lock-renewal and query-timeout budgets. Backoff honours cancellation. A restart or broker redelivery starts a new budget. For example, three deliveries with two local retries each can invoke a handler nine times. Use broker delivery limits with `TransportDefault`. Local retry delays do not survive a process restart.

The policy covers handler dispatch. Malformed input, reply transmission and broker settlement fall outside that retry boundary. An immediate outgoing send made by a handler can repeat when the whole handler retries. A committed outbox batch uses its own dispatch retries. A failure to send a normal query reply can still cause broker redelivery. Duplicate detection records successful commands and events only after all handlers succeed. Monitor [log events](#log-events) 1010–1013 and [`route66.handler.retries`](#metrics).

## Durable broker recovery

Local retries run inside a broker delivery. For longer outages, opt in per queue or subscription with `DurableRetry` and configure a [recovery store and worker](src/Late4dTrain.Route66.Recovery/README.md). A transient handler failure that exhausts local retries moves to durable storage before settlement. The worker invokes just the original consumer endpoint with the original identity. Permanent rejections, queries and Direct dispatch keep their normal behaviour.

Use [RabbitMQ](src/Late4dTrain.Route66.RabbitMq/README.md#durable-retry-and-dead-letter-import) or [Service Bus](src/Late4dTrain.Route66.AzureServiceBus/README.md#durable-retry-and-dead-letter-import) for bounded manual dead-letter imports. Follow the [recovery runbook](src/Late4dTrain.Route66.Recovery/README.md#recovery-runbook) before resuming work. [Outbox quarantine](src/Late4dTrain.Route66.Outbox/README.md#quarantine-and-resume) and [saga quarantine](src/Late4dTrain.Route66.Sagas/README.md#quarantine-and-resume) stay in their own stores. Use [saga deadlines and completion markers](src/Late4dTrain.Route66.Sagas/README.md#durable-deadlines-and-completion-markers) for workflow timing.

The [operator runbook](docs/operations.md#operator-capabilities) covers scoped inspection, resume permissions and cursor lifetimes. Recovery stores use `IRecoveryEndpointQuery` for bounded endpoint pages. Saga stores use `ISagaPageQuery` for bounded worker sweeps and inspection. Use `SagaReadLimits` to adjust those budgets. A running Service Bus processor can report persistent intake errors through the [receive path probe](docs/operations.md#distinguish-idle-intake-from-a-failed-receive-path).

A missing continuation or incompatible conversion [quarantines the affected saga deadline](src/Late4dTrain.Route66.Sagas/README.md#recover-a-failed-deadline). Other eligible deadlines can proceed on the next sweep. The default `SagaDeadlinePolicy` allows five attempts, with a one-minute retry delay, a one-day retry window, a renewable two-minute lease and a ten-minute execution timeout. Override `DeadlinePolicy` in `UseSagas` in code. Await every context operation before returning from a step.

## Store registration and configuration

**Choose one store per enabled feature.** Registration lives in `Late4dTrain.Route66.DependencyInjection`. Each `Use…Store` returns a builder with `EnsureCreated()`. Configure `UseInbox` and `UseOutbox` at most once each. Additional `UseSagas` calls can contribute mappings that share its store, history limit and resend interval.

At the end of every `AddRoute66` call, Route66 checks that each selected store is still the sole unkeyed singleton of its type. Adding or replacing that registration fails validation. Leave the store registrations intact after the final call. Providers already built keep their own registrations.

Select incoming contracts with `For<T>()`. Omitting filters covers every ordinary command and event. An event's subscribers share a single attempt, so they cannot use separate receipt policies. When enabling both features, provide disjoint explicit selections. The outbox already stores the incoming receipt. Queries bypass both policies.

For example, reference `Late4dTrain.Route66.Inbox.SqlServer` and `Late4dTrain.Route66.Outbox.PostgreSql` alongside the transport packages. Supply `Route66__Inbox__Store__ConnectionString` and `Route66__Outbox__Store__ConnectionString` privately. The receiving application defines its handlers and transport routes separately.

```csharp
services.AddRoute66(configuration.GetSection("Route66"), routes =>
{
    routes.Source = new Uri("urn:shop:orders");
    routes.UseInbox(inbox =>
    {
        inbox.For<AcceptOrder>();
        inbox.UseSqlServerStore();
    });
    routes.UseOutbox(outbox =>
    {
        outbox.For<DispatchOrder>();
        outbox.UsePostgreSqlStore();
    });
});
```

```json
{
  "Route66": {
    "Inbox": {
      "Retention": "7.00:00:00",
      "Store": { "Schema": "dbo", "TableName": "route66_inbox", "EnsureCreated": false }
    },
    "Outbox": {
      "PollInterval": "00:00:10",
      "Store": { "Schema": "public", "TableName": "route66_outbox", "EnsureCreated": false }
    }
  }
}
```

| Store choice | Configuration and ownership |
|---|---|
| `UseInMemoryStore()` | Process-local test and development data. No persistence across restarts, coordination across replicas or database enlistment. |
| `UseSqlServerStore(…)` and `UsePostgreSqlStore(…)` | Use `ConnectionString`, `Schema` and `TableName`. A supplied connection factory must transfer a fresh connection each time. The store disposes it, including on failure. A DI-aware factory can resolve singleton dependencies. Inbox and Outbox accept `Func<DbConnection>`. Saga factories return `SqlConnection` or `NpgsqlConnection`. |
| `UseMongoDbStore(…)` | Use `ConnectionString`, `DatabaseName` and `CollectionName`. With an existing `IMongoDatabase`, the caller owns its client. Connection-string registrations own a client per store. Inbox and Outbox need transactions on a replica set or sharded cluster. |
| `UseAzureTableStorageStore(…)` | Sagas only. **We don’t recommend Azure Table Storage for [large sagas](src/Late4dTrain.Route66.Sagas.AzureTableStorage/README.md#limits).** Configure `TableName` and choose one authentication mode. Use `ConnectionString` or an HTTPS `Endpoint` with an application-owned `Azure.Core.TokenCredential` supplied in code. A single entity holds state, pending messages and history. Ordinary business mutations cannot join that write. |
| `UseStore(instance)` | The caller owns the store across provider lifetimes. |
| `UseStore<TStore>()` and `UseStore(sp => new MyStore(...))` | Each provider owns and disposes its singleton. The factory must return a store. |

Provider settings come from `Store` for the parameterless or callback-only overload. A callback runs after binding. Explicit connection strings, databases and factories use code settings for that provider. Automatic creation defaults to off. `Store:EnsureCreated` or a chained `.EnsureCreated()` enables provisioning. Inbox and Outbox initialize on first use or maintenance. Sagas initializes its store before receiving starts under normal sequential host startup. Provision your business objects separately.

### Nested deliveries and reservations

An immediate Direct call must never wait on its caller's uncommitted receipt. Route66 rejects the nested attempt before accessing the store when the consumer, delivery ID and resource match. Fresh sends normally have their own ID. The check applies across Inbox and Outbox. Use dedicated tables and collections for each feature.

With explicit connections, Route66 compares the configured server and database for SQL, or the configured server addresses and database for MongoDB. It ignores credentials and application names. SQL Server compares lock names without regard to case. PostgreSQL uses the quoted schema and table names and recognizes both inline and separate TCP ports. A factory or multi-host connection can hide the target server, and a cluster may have multiple aliases.

Use the optional `ReservationDomain` on both stores when they use aliases or indistinguishable factories. Give one physical database the same non-secret label everywhere, and independent databases different labels. For example, an application using a factory can register its store with `inbox.UsePostgreSqlStore(open, settings => settings.ReservationDomain = "orders-west")`. Configuration binding accepts `Route66:Inbox:Store:ReservationDomain` and `Route66:Outbox:Store:ReservationDomain`. A label controls only the in-process check. It never changes persisted IDs or moves data. When a location is unknown, Route66 conservatively blocks reuse of the same identity on a matching resource.

A custom store without `IReservationDomain` can wrap any other store. While an ancestor holds a reservation, Route66 therefore blocks the same consumer and delivery ID if either store has no domain. Forward the wrapped store’s domain to distinguish independent resources. The guard follows the execution context of awaited calls. Independent consumers can still wait for a transaction to commit or roll back.

### Before the first delivery

1. **Choose a stable application identity.** Give each receiving application a distinct `Source` and use the same value on all its replicas. Use consistent saga names, correlation keys and receipt selections.
2. **Register outgoing routes.** Include each command and event that a handler can send, even if the application has no local subscribers. [Saga steps](src/Late4dTrain.Route66.Sagas/README.md#consistency) check routes before buffering. Keep routes and wire names available while sends are pending. Custom routers used to buffer or replay saga messages must expose their registered contracts through `IOutgoingRouteCatalog`.
3. **Provision storage.** Create business tables or collections separately. If the application cannot create schema objects, run the provider's setup script with an appropriate account. The [SQL Server Outbox script](src/Late4dTrain.Route66.Outbox.SqlServer/README.md#provisioning-and-recovery) creates the table and any missing pending, completed and quarantine indexes. It preserves rows and existing named indexes.
4. **Start recovery workers.** A running Generic Host starts the registered background services. With a bare service provider, call `await provider.EnsureSagaStoreCreatedAsync()` before dispatch to provision a durable saga store. Arrange for [pending saga sends](src/Late4dTrain.Route66.Sagas/README.md#consistency) and [Outbox batches](src/Late4dTrain.Route66.Outbox/README.md) to be retried.

Custom stores can expose read-only receipt checks with `IInboxReceiptLookup` or `IOutboxReceiptLookup`. Forward the lookup through decorators. A committed Outbox batch counts as a receipt even while its outgoing messages await delivery.

## Standalone durable inbox

Reference the receiving application's provider, for example [`Late4dTrain.Route66.Inbox.SqlServer`](src/Late4dTrain.Route66.Inbox.SqlServer/README.md). The incoming receipt and business writes made through the [inbox session](src/Late4dTrain.Route66.Inbox/README.md) commit together.

```csharp
services.AddRoute66(routes =>
{
    routes.Source = new Uri("urn:shop:orders");
    routes.UseInbox(inbox =>
    {
        inbox.For<PlaceOrder>();
        inbox.UseSqlServerStore(ordersConnection).EnsureCreated();
    });
    // Register the handler and incoming route as usual.
});
```

For PostgreSQL select [`inbox.UsePostgreSqlStore(ordersConnection)`](src/Late4dTrain.Route66.Inbox.PostgreSql/README.md). For MongoDB select [`inbox.UseMongoDbStore(database)`](src/Late4dTrain.Route66.Inbox.MongoDb/README.md). Inject `IInboxSession` and use both its connection and transaction for SQL writes, or pass `IMongoDbInboxSession.Session` to each MongoDB operation. Route66 owns the transaction.

Route66 resolves event subscribers in the handler scope before opening the inbox transaction. An empty list creates no receipt. A committed receipt skips handler callbacks on redelivery while allowing [recovery of pending saga sends](#messages-delivered-more-than-once). A failure or cancellation before commit rolls back enlisted writes and releases the receipt for retry.

Use the same `Source` on all replicas and a distinct one per receiving application. The inbox identifies broker deliveries by producer source and message ID, scoped to the endpoint when named. Direct deliveries use the message ID. Keep receipts beyond the longest expected redelivery window. Cleanup defaults to one batch of 1,000 receipts per minute per host after seven days of retention.

**Sends are immediate.** A rollback cannot undo a publish, HTTP call or write outside the transaction. Use the outbox when outgoing messages need to survive a failure. Both features can run in one application with disjoint `For<T>()` selections. Omitting filters selects all ordinary commands and events. Queries and saga-only deliveries do not reserve ordinary receipts.

When removing the last ordinary subscriber or a command decorator, keep the same `Source`, receipt store and contract selection for the redelivery window. The [saga-only lookup](src/Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) checks for work already committed by the ordinary handler.

## Transactional publishing from an API or job

Give the application a stable `Source` and set `outbox.ProducerOnly = true` in `UseOutbox` to keep incoming handlers independent. Use `outbox.EnableProducers = true` to keep the handler selection and add producer operations. Both share a store and a dispatch worker. [Provision the outbox](src/Late4dTrain.Route66.Outbox/README.md#provision-an-outbox) before staging work in a caller-owned transaction.

Use [`IProducerOutbox.ExecuteAsync`](src/Late4dTrain.Route66.Outbox/README.md#submit-an-order) to save application writes, outgoing messages and future deliveries in a single transaction. Use a stable operation key and a fingerprint of the immutable request. A matching retry returns the original IDs. If a commit response is lost, check `FindAsync` with the same key and fingerprint.

An application that already owns a transaction can [stage the work](src/Late4dTrain.Route66.Outbox/README.md#join-a-transaction) using a relational transaction, a MongoDB session or the [EF Core adapter](src/Late4dTrain.Route66.Outbox.EntityFrameworkCore/README.md). The caller commits the transaction or rolls back on any error. A worker discovers committed batches. Delivery is at least once.

## Transactional outbox for ordinary handlers

Reference [`Late4dTrain.Route66.Outbox.PostgreSql`](src/Late4dTrain.Route66.Outbox.PostgreSql/README.md) in the receiving application for this example. The business writes, receipt and buffered messages commit in one PostgreSQL transaction.

```csharp
services.AddRoute66(routes =>
{
    routes.Source = new Uri("urn:shop:orders");
    routes.UseOutbox(outbox =>
    {
        outbox.For<PlaceOrder>();
        outbox.UsePostgreSqlStore(ordersConnection).EnsureCreated();
    });
    // Register your existing incoming and outgoing routes here.
});
```

For SQL Server use [`outbox.UseSqlServerStore(ordersConnection)`](src/Late4dTrain.Route66.Outbox.SqlServer/README.md). For a MongoDB replica set use `outbox.UseMongoDbStore(database)`. Choose one store. Use a stable, distinct `Source` for each application and the same value for its replicas.

**Enlist the business write.** Use the injected [`IOutboxSession` connection and transaction](src/Late4dTrain.Route66.Outbox/README.md#postgresql-example) or pass [`IMongoDbOutboxSession.Session`](src/Late4dTrain.Route66.Outbox.MongoDb/README.md#register-the-store) to MongoDB operations. Independent writes and external calls cannot be rolled back by Route66.

When using SQL, assign the injected session's transaction to each command created on its connection. For example, assume `orders` already exists and `orderId` is the identifier to mark as dispatched.

```csharp
await using var command = session.Connection.CreateCommand();
command.Transaction = session.Transaction;
command.CommandText = "UPDATE orders SET dispatched = TRUE WHERE id = @id";
var parameter = command.CreateParameter();
parameter.ParameterName = "@id";
parameter.Value = orderId;
command.Parameters.Add(parameter);
if (await command.ExecuteNonQueryAsync(token) != 1)
{
    throw new InvalidOperationException("Expected exactly one order.");
}
await context.PublishAsync(new OrderDispatched(orderId), token);
```

Register the event route before dispatch. The handler awaits `SendAsync` and `PublishAsync` through its context or the injected router to buffer snapshots. A failed attempt rolls back its transaction. On commit, Route66 sends the batch in order and records progress after each message. A hosted worker retries undelivered messages with the original IDs. Delivery remains **at least once**. Use idempotent consumers. Router queries, scheduling and withdrawal remain immediate. Inject `IOutboxScheduler` to [schedule or cancel messages inside the transaction](src/Late4dTrain.Route66.Outbox/README.md#durable-scheduling-in-handlers). The dispatcher releases the transaction and connection before sending. Each Direct child has its own scope and can use its own transaction. An immediate nested call that would wait on its caller's reserved identity fails with `InvalidOperationException`.

The [saga runner](src/Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) keeps saga sends independent of this transaction, including when a command or event decorator calls the saga adapter. An ordinary rollback can discard the decorator's buffered messages while the saga's saved messages remain available for delivery.

See [recovery, leases and duplicate detection](src/Late4dTrain.Route66.Outbox/README.md#recovery-and-duplicates) for retention, post-commit failures and manual dispatch.

To [quarantine and resume failed sends](src/Late4dTrain.Route66.Outbox/README.md#quarantine-and-resume), set a stable `Source` and configure `MaxDeliveryAttempts`. A quarantined message holds its place in the batch. Resume continues from that message with the original IDs. Other batches remain eligible for dispatch.

For [renewable leases](src/Late4dTrain.Route66.Outbox/README.md#renewable-leases), set `DeliveryTimeout` per send, including conversion of the stored message. Setting `MaxDeliveryAttempts` also enables renewal with a default timeout of five minutes. Both settings require `IOutboxLeaseStore`. With neither setting, delivery retains the fixed lease and unlimited retries. A timed-out send may already have reached the broker. Use the original message ID to reconcile the outcome.

## Queries over brokers

A query can go to another application over Azure Service Bus or RabbitMQ, and `QueryAsync` returns its answer as if the handler were handled directly. The asking application routes the query with `Query<T>().To(queue)`; the answering application receives it like any other message, with an ordinary `IQueryHandler`:

```csharp
// The front of house asks the bar over RabbitMQ, and the kitchen over Service Bus.
options.UseRabbitMq(rabbitMqConnectionString, rabbitMq =>
{
    rabbitMq.Query<GetDrinks>().To("bar-queries");
});

options.UseAzureServiceBus(serviceBusConnectionString, serviceBus =>
{
    serviceBus.AnswerQueue = "front-of-house-answers";
    serviceBus.Query<GetDishes>().To("kitchen-queries");
});

// In the bar: receive the RabbitMQ query
options.UseRabbitMq(rabbitMqConnectionString, rabbitMq => rabbitMq.Receive<GetDrinks>().From("bar-queries"));

// In the kitchen: receive the Service Bus query
options.UseAzureServiceBus(serviceBusConnectionString, serviceBus =>
    serviceBus.Receive<GetDishes>().WithHandler<GetDishesHandler>().From("kitchen-queries"));
```

```csharp
IReadOnlyList<Drink> drinks = await queryRouter.QueryAsync<GetDrinks, IReadOnlyList<Drink>>(new GetDrinks());
```

**Where answers come back:**
- **RabbitMQ:** through direct reply-to. The asking application consumes the pseudo-queue `amq.rabbitmq.reply-to` on the channel it sends its queries on, and the broker hands each answer straight back to that channel. There's no queue to create, and nothing is left behind when the application stops.
- **Service Bus:** to `AnswerQueue`, a queue with sessions. Each instance of the asking application receives a session of its own, so instances can share the queue and each gets its own answers. `EnsureCreated()` creates it with sessions; created any other way, it needs `RequiresSession`. A query route without an `AnswerQueue` fails at `AddRoute66`.

**Broker query timeouts.** `QueryTimeout` bounds the reply wait and defaults to 30 seconds. Set `QueryLimits.TotalTimeout` to cover admission, reply receiver startup, serialization, publication and reading the answer under one deadline. The request TTL and reply wait respect the remaining budget. Expiry raises `QueryTimeoutException`. Caller cancellation takes precedence. A published request may still run after the caller stops waiting. Route66 never resends it automatically.

`QueryLimits.MaxPending` limits concurrent queries independently of publisher capacity. Excess calls fail with `BrokerOverloadedException` and reason `pending_queries`. Unfinished work that ignores cancellation occupies its slot until it exits. `TotalTimeout` and `MaxPending` are optional. `QueryLimits.ShutdownTimeout` defaults to 30 seconds for the reply resource. See [RabbitMQ](src/Late4dTrain.Route66.RabbitMq/README.md#query-limits) and [Service Bus](src/Late4dTrain.Route66.AzureServiceBus/README.md#query-limits) for examples.

**Untrusted reply routes.** Configure `StrictReplies` on each receiving broker registration. Choose explicit `Queues`, RabbitMQ `DirectReplyTo` or `DenyAll`. Use `DenyAll` where replies are never allowed. A missing policy retains trusted behaviour, which can disclose internal exception details or send replies to producer-selected destinations. Strict mode checks the destination and Service Bus session before reading queries, including unknown message types that can generate rejection replies. See [RabbitMQ](src/Late4dTrain.Route66.RabbitMq/README.md#restrict-query-replies) and [Service Bus](src/Late4dTrain.Route66.AzureServiceBus/README.md#restrict-query-replies).

**Failures with trusted reply settings**
- **The handler fails** — After any configured retries, a failure reply carries the exception’s type and message. `QueryAsync` throws `QueryFailedException` with `ErrorType`, `ErrorMessage` and `AnsweredBy`, the answering application’s [source](#setting-the-source). The stack trace stays in event 1006 on the answering side. The default behavior completes the request after sending the reply. A permanent failure also rejects the request.
- **The answering application can't read the query, or doesn't receive it on that queue:** `QueryFailedException` too, with `ErrorType` `route66.rejected`, and the query is dead-lettered or rejected like any message that can never be handled.
- **Nothing receives from the queue:** the query times out.
- **The queue doesn't exist:** sending fails at once. RabbitMQ throws `PublishException`, because queries are mandatory; Service Bus throws a `ServiceBusException`.

**The answer** is a CloudEvent too:
- `type`: the query's type, followed by `.answered`, or `.failed` for a failure;
- `causationid`: the query's ID, which is how the asking application matches the answer to the caller waiting for it;
- `correlationid`: the query's conversation, which the answering handler runs in, as any received message's handler does;
- the data: the result, serialized with the answering application's serializer, or nothing for a null result. A failure's data is a `QueryFailure`: `ErrorType` and `Message`.

**A null result comes back as null**, and `QueryAsync` returns it rather than throwing, even where `TResult` isn't nullable. The answering handler's `null` and an answer whose data is empty are the same thing on the wire, so declare the result nullable, `IQuery<DinnerDetails?>`, when the handler can return none.

**Not skipped:** `RememberHandledMessages` never skips a query. One delivered again is answered again.

**Queues only:** queries are received from queues, never from topic subscriptions, where every subscription would answer.

## Creating queues, topics and subscriptions

In a developer environment, Route66 can create what the routes use when the application starts, so nothing has to be set up by hand first. Call `EnsureCreated()` on what `UseAzureServiceBus` or `UseRabbitMq` returns:

```csharp
services.AddRoute66(options =>
{
    options.UseAzureServiceBus(serviceBusConnectionString, serviceBus =>
    {
        serviceBus.Publish<DinnerIsReady>().To("dinner-events");
        serviceBus.Receive<DinnerIsReady>().From("dinner-events", "kitchen");
    }).EnsureCreated();

    options.UseRabbitMq(rabbitMqConnectionString, rabbitMq =>
    {
        rabbitMq.Send<MakeDinner>().To("make-dinner");
        rabbitMq.Receive<MakeDinner>().From("make-dinner");
        rabbitMq.Receive<TableBooked>().From("kitchen-table-events").BoundTo("table-events", "table.*");
    }).EnsureCreated();
});
```

- **What's created:** only what's missing, before anything starts receiving. Service Bus gets queues, topics, subscriptions that only select the types received from them, and the `AnswerQueue`, with sessions. RabbitMQ gets quorum queues with dead-letter queues, topic exchanges, and bindings. Queries' queues are created on both sides: where they're sent, and where they're received.
- **What's left alone:** what already exists is never deleted or reconfigured.
- **Production:** it doesn't replace infrastructure code. In production, create the entities with Terraform or similar, and leave out `EnsureCreated()` so that the application doesn't need permission to create them.
- **Details:** see the [Azure Service Bus guide](src/Late4dTrain.Route66.AzureServiceBus/README.md#creating-queues-topics-and-subscriptions) and the [RabbitMQ guide](src/Late4dTrain.Route66.RabbitMq/README.md#declaring-queues-exchanges-and-bindings). [Saga stores](src/Late4dTrain.Route66.Sagas/README.md#creating-the-schema) have an `EnsureCreated()` of their own.

---

## Monitoring and incident response

Install [Operations DI](src/Late4dTrain.Route66.Operations.Extensions.Microsoft.DependencyInjection/README.md) in the host. Add it separately from `AddRoute66`. The example assumes a named receiver and the durable recovery worker are already configured.

```csharp
services.AddRoute66Operations("dinners", o =>
{
    o.Receiver("board", "order-board");
    o.Receiver("notify", "notifications", required: false);
    o.Worker("retries", "recovery");
    o.Work("pending", "recovery", dueWarning: TimeSpan.FromMinutes(2));
});
```

Filter health checks by `live` or `ready`. A quiet active receiver remains healthy. Readiness can change without changing intake. The registration maps no HTTP routes. Install [Operations.Recovery](src/Late4dTrain.Route66.Operations.Recovery/README.md) for in-process repair. Expose [management endpoints](src/Late4dTrain.Route66.Operations.AspNetCore/README.md) only in an authenticated host. See the [dashboard, alerts and incident procedures](docs/operations.md).

## Logging

Route66 logs through `Microsoft.Extensions.Logging`, the same `ILogger` the rest of .NET uses. Its logs go wherever your application's go: the console, Serilog, NLog, Seq, Application Insights or OpenTelemetry. There's nothing to set up. Route66 uses the `ILoggerFactory` that `AddLogging` registers, and the Generic Host and ASP.NET Core call `AddLogging` for you. Without it, Route66 logs nothing.

**Categories:** everything Route66 logs is under `Late4dTrain.Route66`, one category per class, such as `Late4dTrain.Route66.AzureServiceBus.ServiceBusReceiveLoop`. One setting adjusts all of it:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Late4dTrain.Route66": "Warning"
    }
  }
}
```

**Levels:**

| Level | What's logged |
|---|---|
| Debug | Every message sent, published, scheduled or handled (with how long handling took), queries' answers sent and received, and sagas starting and finishing |
| Information | Receiving starting and stopping, entities `EnsureCreated()` created, messages skipped as already handled, and saga messages the resender recovered |
| Warning | Messages Route66 rejects or dead-letters, answers with nowhere to go or that can't be read, saga messages that couldn't be sent yet (they're kept and sent again), event queues bound to nothing, and an unreachable handled-message cache |
| Error | A handler failing on a received or scheduled message (for a query, its failure is also sent back), and receiving itself failing |

**The message's scope:** while a message's handlers run, Route66 opens a logging scope with four properties: `MessageType`, `MessageId`, `CorrelationId` and `CausationId`.
- **What carries it:** everything logged inside the scope, by Route66 or by your handlers' own `ILogger`s. So you can find a whole conversation's logs, across applications, by its `CorrelationId`.
- **How it shows:** each provider shows scopes its own way. Serilog and OpenTelemetry add them as properties; the console shows them when `IncludeScopes` is on.
- **Nesting:** a direct message handled inside another message's handler nests its scope inside that handler's scope. The innermost scope is the message being handled.

**What's never logged:** message contents.
- **What is logged:** message IDs, .NET type names, queue, topic and exchange names, and saga names and keys. Don't use personal data, such as an email address, as a saga key.
- **Rejected messages:** the reason Route66 logs for a rejected message can include the serializer's error message. The default serializer's messages don't contain the data.

**Exceptions:** each exception is logged once, where Route66 deals with it:
- in a receive loop, which hands the message back to the broker to be delivered again;
- where a received query's handler fails, and the failure is sent back to the application that asked;
- in the Direct scheduler, where nobody awaits the handler;
- in the saga resender.

An exception that reaches your own code, such as a handler's exception thrown from a direct `SendAsync`, is yours to log; Route66 doesn't log it as well.

**Without dependency injection:** `HandlerRunner`, the transports, receive loops, entity creators and the scheduler take a logger in their constructors. Most want the closed generic for their own category, such as `ILogger<HandlerRunner>`, which `ILoggerFactory.CreateLogger<T>()` returns; a plain `ILogger` won't compile for those.

### Log events

Every log has a stable event ID, so you can filter or alert on it. Each package has its own range: 1000–1999 for the core, 2000–2999 for Direct, 3000–3999 for Azure Service Bus, 4000–4999 for RabbitMQ and 5000–5999 for sagas. Categories are shown without the `Late4dTrain.Route66.` prefix.

| ID | Name | Level | Category | When |
|---|---|---|---|---|
| 1001 | `HandlingMessage` | Debug | `Handling.HandlerRunner` | A message's handlers are about to run |
| 1002 | `MessageHandled` | Debug | `Handling.HandlerRunner` | They finished, with `ElapsedMilliseconds` |
| 1003 | `MessageAlreadyHandled` | Information | `Receiving.ReceivedMessageProcessor` | A received message was skipped: this application already handled it |
| 1004 | `HandledMessageCheckFailed` | Warning | `Receiving.ReceivedMessageProcessor` | The handled-message store couldn't be read; the message is handled |
| 1005 | `HandledMessageNotRemembered` | Warning | `Receiving.ReceivedMessageProcessor` | A handled message couldn't be remembered; a redelivery would be handled again |
| 1006 | `QueryAnswerFailed` | Error | `Receiving.ReceivedMessageProcessor` | A received query's handler threw; the failure is sent back to the application that asked |
| 1007 | `QueryAnswered` | Debug | `Querying.PendingQueries` | A query sent over a broker got its answer, with `ElapsedMilliseconds` |
| 1008 | `AnswerNotExpected` | Debug | `Querying.PendingQueries` | An answer arrived for a query that had stopped waiting, usually because it timed out |
| 1009 | `RejectionReplyCreationFailed` | Warning | `Receiving.ReceivedMessageProcessor` | Could not create a failure reply for a rejected message |
| 1010 | `HandlerRetryScheduled` | Warning | `Handling.HandlerRunner` | Handler failure, message ID, retry number, limit and delay |
| 1011 | `HandlerRetriesStopped` | Warning | `Handling.HandlerRunner` | Retry budget exhausted or predicate declined the failure, with the final action |
| 1012 | `RetryClassificationFailed` | Error | `Handling.HandlerRunner` | The retry predicate threw. The original failure is treated as permanent. |
| 1013 | `HandlerScopeDisposalFailed` | Error | `Handling.HandlerRunner` | Scope disposal also failed after a handler error. The handler error takes precedence. |
| 2001 | `MessageScheduled` | Debug | `Direct.DirectScheduler` | A direct message was scheduled |
| 2002 | `ScheduledMessageCancelled` | Debug | `Direct.DirectScheduler` | It was cancelled before its handlers started |
| 2003 | `ScheduledMessageFailed` | Error | `Direct.DirectScheduler` | A scheduled message's handler threw |
| 2004 | `ScheduledMessagesDropped` | Warning | `Direct.DirectScheduler` | Scheduled messages were still waiting at shutdown, and were dropped |
| 3001 | `CommandSent` | Debug | `AzureServiceBus.ServiceBusCommandTransport` | A command was sent to its queue |
| 3002 | `EventPublished` | Debug | `AzureServiceBus.ServiceBusEventTransport` | An event was published to its topic |
| 3003 | `MessageScheduled` | Debug | `AzureServiceBus.ServiceBus{Command,Event}Transport` | A message was scheduled, with its sequence number |
| 3004 | `ScheduledMessageCancelled` | Debug | `AzureServiceBus.ServiceBus{Command,Event}Transport` | A scheduled message was cancelled |
| 3005 | `ScheduledMessageNotCancelled` | Debug | `AzureServiceBus.ServiceBus{Command,Event}Transport` | Cancelling found nothing to cancel |
| 3006 | `QuerySent` | Debug | `AzureServiceBus.ServiceBusQueryTransport` | A query was sent to its queue, naming the answer queue and session |
| 3007 | `AnswerSent` | Debug | `AzureServiceBus.ServiceBusReceiveLoop` | A received query's answer was sent to the asking application's answer queue |
| 3010 | `ReceivingStarted` | Information | `AzureServiceBus.ServiceBusReceiveLoop` | Receiving from a queue or subscription started |
| 3011 | `ReceivingStopped` | Information | `AzureServiceBus.ServiceBusReceiveLoop` | It stopped |
| 3012 | `MessageHandlingFailed` | Error | `AzureServiceBus.ServiceBusReceiveLoop` | Processing failed and the receiver will request abandonment |
| 3013 | `MessageDeadLettered` | Warning | `AzureServiceBus.ServiceBusReceiveLoop` | A message was dead-lettered, with the reason |
| 3014 | `ReceivingFailed` | Error | `AzureServiceBus.ServiceBus{ReceiveLoop,AnswerReceiver}` | The Service Bus processor reported an error |
| 3015 | `AnswerNotSent` | Warning | `AzureServiceBus.ServiceBusReceiveLoop` | A query was answered, but had no `ReplyTo` to send the answer to |
| 3016 | `ReceivingAnswersStarted` | Information | `AzureServiceBus.ServiceBusAnswerReceiver` | Receiving answers from the answer queue started, on the first query |
| 3017 | `UnreadableAnswer` | Warning | `AzureServiceBus.ServiceBusAnswerReceiver` | A message on the answer queue wasn't a CloudEvent, and was ignored |
| 3018 | `RejectionReplyFailed` | Warning | `AzureServiceBus.ServiceBusReceiveLoop` | Could not send the failure reply for a rejected message |
| 3020 | `QueueCreated` | Information | `AzureServiceBus.ServiceBusEntityCreator` | `EnsureCreated()` created a queue |
| 3021 | `TopicCreated` | Information | `AzureServiceBus.ServiceBusEntityCreator` | It created a topic |
| 3022 | `SubscriptionCreated` | Information | `AzureServiceBus.ServiceBusEntityCreator` | It created a subscription |
| 3023 | `SubscriptionRuleAdded` | Information | `AzureServiceBus.ServiceBusEntityCreator` | It added a type rule to an existing subscription |
| 3024 | `AnswerQueueCreated` | Information | `AzureServiceBus.ServiceBusEntityCreator` | It created the answer queue, with sessions |
| 4001 | `CommandSent` | Debug | `RabbitMq.RabbitMqCommandTransport` | A command was sent to its queue |
| 4002 | `EventPublished` | Debug | `RabbitMq.RabbitMqEventTransport` | An event was published to its exchange |
| 4003 | `CommandScheduled` | Debug | `RabbitMq.RabbitMqCommandTransport` | A command was scheduled |
| 4004 | `EventScheduled` | Debug | `RabbitMq.RabbitMqEventTransport` | An event was scheduled |
| 4005 | `ScheduledMessageNotCancelled` | Debug | `RabbitMq.RabbitMq{Command,Event}Transport` | Cancelling was asked for; RabbitMQ can't withdraw a scheduled message |
| 4006 | `QuerySent` | Debug | `RabbitMq.RabbitMqQueryTransport` | A query was sent to its queue; its answer comes back by direct reply-to |
| 4007 | `AnswerSent` | Debug | `RabbitMq.RabbitMqReceiveLoop` | A received query's answer was sent to its `reply_to` |
| 4010 | `ReceivingStarted` | Information | `RabbitMq.RabbitMqReceiveLoop` | Consuming a queue started |
| 4011 | `ReceivingStopped` | Information | `RabbitMq.RabbitMqReceiveLoop` | It stopped |
| 4012 | `MessageHandlingFailed` | Error | `RabbitMq.RabbitMqReceiveLoop` | Processing failed and the receiver will request requeue |
| 4013 | `MessageRejected` | Warning | `RabbitMq.RabbitMqReceiveLoop` | A message was rejected without requeue, with the reason |
| 4014 | `AnswerNotSent` | Warning | `RabbitMq.RabbitMqReceiveLoop` | A query was answered, but had no `reply_to` to send the answer to |
| 4015 | `UnreadableAnswer` | Warning | `RabbitMq.RabbitMqQueryChannel` | A message that arrived as an answer wasn't a CloudEvent, and was ignored |
| 4016 | `RejectionReplyFailed` | Warning | `RabbitMq.RabbitMqReceiveLoop` | Could not publish the failure reply for a rejected message |
| 4017 | `ReceiverRecoveryFailed` | Warning | `RabbitMq.RabbitMqReceiveLoop` | A consumer recovery attempt failed and another attempt is due |
| 4018 | `ReceiverFaulted` | Error | `RabbitMq.RabbitMqReceiveLoop` | Automatic consumer supervision failed. Inspect the receiver snapshot |
| 4020 | `QueueCreated` | Information | `RabbitMq.RabbitMqEntityCreator` | `EnsureCreated()` declared a queue and its dead-letter queue |
| 4021 | `ExchangeCreated` | Information | `RabbitMq.RabbitMqEntityCreator` | It declared an exchange |
| 4022 | `BindingCreated` | Debug | `RabbitMq.RabbitMqEntityCreator` | It bound a queue to an exchange |
| 4030 | `EventQueueNotBound` | Warning | `RabbitMq.RabbitMqEntityCreator` | It declared a queue for events but had nothing to bind it to |
| 5001 | `SagaStarted` | Debug | `Sagas.SagaRunner` | A saga started |
| 5002 | `SagaFinished` | Debug | `Sagas.SagaRunner` | A saga finished |
| 5003 | `MessageAlreadyHandled` | Information | `Sagas.SagaRunner` | A saga skipped a message it had already handled |
| 5004 | `NoSagaRunning` | Information | `Sagas.SagaRunner` | A message for a saga that isn't running was ignored |
| 5005 | `SagaChangedMeanwhile` | Debug | `Sagas.SagaRunner` | Another message changed the saga first; the step runs again |
| 5006 | `StepMessagesNotSent` | Warning | `Sagas.SagaRunner` | A step was saved but its messages couldn't be sent yet; they're kept with the saga |
| 5007 | `SagaCancelled` | Debug | `Sagas.SagaRunner` | A saga was cancelled |
| 5008 | `SagaInstanceChanged` | Information | `Sagas.SagaRunner` | A retry was skipped because its original saga instance was gone or replaced |
| 5010 | `UnsentMessagesResent` | Information | `Sagas.SagaUnsentMessageResender` | The resender sent a saga's leftover messages |
| 5011 | `ResendingFailed` | Warning | `Sagas.SagaUnsentMessageResender` | Sending them failed; it tries again later |
| 5012 | `LookingForUnsentMessagesFailed` | Error | `DependencyInjection.SagaUnsentMessageResendService` | Searching the store for leftover messages failed |
| 5013 | `MaintenanceFailed` | Warning | `Sagas.SagaRecoveryOperations` | A saga deadline or completion marker could not be processed |
| 5014 | `DeadlineQuarantined` | Warning | `Sagas.SagaRecoveryOperations` | A saga deadline entered quarantine after a permanent failure or an exhausted retry budget |
| 6001 | `OutboxDuplicate` | Information | `Outbox.OutboxDispatcher` | A committed outbox receipt skipped ordinary handlers |
| 6002 | `OutboxDeliveryFailed` | Warning | `Outbox.OutboxDispatcher` | Dispatch failed and the committed batch remains pending |
| 6003 | `OutboxSweepFailed` | Error | `Outbox.OutboxDispatcher` | A recovery sweep failed |
| 6004 | `OutboxLeaseLost` | Warning | `Outbox.OutboxDispatcher` | A worker lost ownership or its saved position changed |
| 6005 | `OutboxTransactionCleanupFailed` | Error | `Outbox.OutboxDispatcher` | Disposing a handler transaction failed |
| 6006 | `OutboxDelivered` | Debug | `Outbox.OutboxDispatcher` | A batch was fully dispatched |
| 7001 | `InboxDuplicate` | Information | `Inbox.InboxMaintenance` | A committed inbox receipt skipped ordinary handlers |
| 7002 | `InboxCommitted` | Debug | `Inbox.InboxMaintenance` | The receipt and enlisted writes committed |
| 7003 | `InboxPurged` | Debug | `Inbox.InboxMaintenance` | Cleanup removed expired receipts |
| 7004 | `InboxPurgeFailed` | Error | `Inbox.InboxMaintenance` | Cleanup failed and will retry at the next interval |
| 7005 | `InboxTransactionCleanupFailed` | Error | `Inbox.InboxMaintenance` | Disposing the inbox transaction failed |
| 9001 | `ObservationUnavailable` | Warning | `OperationsPoller` | A named probe stopped returning fresh observations |
| 9002 | `ObservationRestored` | Information | `OperationsPoller` | A previously unavailable observation is available again |

Saga steps log under `Sagas.SagaRunner`. Filter by `SagaName` to follow a specific saga.

## Tracing and metrics

Route66 records traces and metrics with .NET's `ActivitySource` and `Meter`, following the OpenTelemetry [semantic conventions for messaging](https://opentelemetry.io/docs/specs/semconv/messaging/). OpenTelemetry, or anything else that listens to them, picks them up without an adapter:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(Route66Telemetry.ActivitySourceName))
    .WithMetrics(metrics => metrics.AddMeter(Route66Telemetry.MeterName));
```

Both names are `Late4dTrain.Route66`. Nothing is recorded unless something listens, so it costs next to nothing otherwise.

### Spans

| Span | Kind | Covers |
|---|---|---|
| `send {queue or topic}`, `schedule {queue or topic}` | Producer | A Service Bus send or schedule, including a query and its answer |
| `publish {destination}` | Producer | A RabbitMQ publish, immediate or scheduled, including a query and its answer |
| `process {destination}` | Consumer | A received message, from its arrival until it's settled |
| `handle {message type}` | Internal | A message's handlers running, whether the message arrived through Direct or from a broker. The name uses the short type name, `handle MakeDinner`; the full name is on the `route66.message.type` attribute. |

**Across the broker:**
- **Carried in the message:** the send span's W3C trace context travels in the message as the CloudEvents `traceparent` and `tracestate` attributes; see [Message format](#message-format-cloudevents).
- **Continued by the receiver:** the receiver's process span continues that trace, so one trace shows a message from its send to its handlers, across applications.
- **Other senders:** this works for messages from other senders too, in any language, as long as they set those attributes.

**Parent or link:**
- **Default:** a process span that starts outside any other span is the child of the sender's span.
- **Inside another span:** a process span that starts inside another span (for example when the Service Bus or RabbitMQ client library's own tracing is on) becomes that span's child instead, with a link to the sender's span. That's what the conventions recommend.

**Handle spans** are children of the process span. For a direct message, they're children of the span the message was sent from. For a scheduled direct message, they're still children of the span it was scheduled from, even though they run later.

**Destination names:**

| Broker | Sending | Processing |
|---|---|---|
| Service Bus | The queue or topic | The queue or topic, with `messaging.destination.subscription.name` for a subscription |
| RabbitMQ | `{exchange}:{routing key}`. A command or a query, through the default exchange, is just its queue. An answer is `amq.rabbitmq.reply-to`, with `messaging.destination.temporary`. | `{exchange}:{routing key}:{queue}`, leaving out empty parts, and the queue when it equals the routing key |

**Attributes:**
- **All messaging spans:**
  - `messaging.system`: `servicebus` or `rabbitmq`;
  - `messaging.operation.name`: `send`, `schedule`, `publish` or `process`;
  - `messaging.operation.type` and `messaging.destination.name`;
  - `messaging.message.id`: the CloudEvents `id`;
  - `messaging.message.conversation_id`: the correlation ID;
  - `cloudevents.event_id`, `cloudevents.event_source`, `cloudevents.event_type` and `cloudevents.event_spec_version`.
- **Service Bus process spans:** `messaging.servicebus.message.delivery_count` and `messaging.servicebus.message.enqueued_time`.
- **RabbitMQ spans:** `messaging.rabbitmq.destination.routing_key`, and on process spans `messaging.rabbitmq.message.delivery_tag`.
- **Handle spans:** `route66.message.type`, `route66.message.kind` (`command`, `event` or `query`), `route66.message.id`, `route66.message.correlation_id` and `route66.message.causation_id`.

**Failures:** a failed span gets status `Error`, an `exception` event and `error.type`:
- **A handler or the broker threw:** the exception's type;
- **The message can never be handled and was rejected or dead-lettered:** `route66.rejected`.

**Message contents are never put in spans.** A span's status description and `exception` event carry an exception's message, which comes from your handler or the broker's client library.

### Metrics

A synchronous `MeterListener` exception during measurement can drop a metric. It cannot change a handler result, broker settlement, producer commit or recovery decision. Keep listeners fast because they run on the recording thread.

| Instrument | Type | Unit | Attributes | Measures |
|---|---|---|---|---|
| `messaging.client.sent.messages` | Counter | `{message}` | `messaging.system`, `messaging.operation.name`, `messaging.operation.type`, `messaging.destination.name`, `error.type` | Attempted messages in sends, publications and schedules. Admission rejections are counted separately. A Service Bus batch contributes its item count. |
| `messaging.client.operation.duration` | Histogram | `s` | The same | How long each of those took |
| `messaging.client.consumed.messages` | Counter | `{message}` | `messaging.system`, `messaging.operation.name`, `messaging.operation.type`, `messaging.destination.name`, `messaging.destination.subscription.name` | Messages received from a broker |
| `messaging.process.duration` | Histogram | `s` | The same, and `error.type` | How long processing a received message took, until it was settled |
| `route66.settlements` | Counter | `{settlement}` | `messaging.system`, `route66.endpoint`, `route66.processing.result`, `route66.settlement.operation`, `route66.settlement.outcome` | One measurement per local broker settlement call |
| `route66.unhandled_events` | Counter | `{event}` | `route66.message.type` | Fresh, readable broker events on optional routes with no handler |
| `route66.handler.duration` | Histogram | `s` | `route66.message.type`, `route66.message.kind`, `error.type` | How long a message's handlers took, through Direct or received |
| `route66.handler.retries` | Counter | `{retry}` | `route66.message.type`, `error.type` | Local handler retries started after backoff. Excludes initial attempts, broker redeliveries and cancelled delays. |
| `route66.outbox.operations` | Counter | `{operation}` | `route66.outcome` | Producer outcomes of `committed`, `duplicate`, `staged`, `conflict` or `indeterminate`. A staged result still requires a caller commit. |
| `route66.outbox.schedule.lateness` | Histogram | `s` | None | Seconds between the original due time and the start of a scheduled dispatch attempt, including retries |
| `route66.outbox.delivery.failures` | Counter | `{failure}` | `route66.reason`, `route66.outcome` | Failed sends recorded as deferred or quarantined when a retry budget is enabled |
| `route66.outbox.delivery.attempts` | Histogram | `{attempt}` | None | Attempts at the failed position when a deferral or quarantine is recorded |
| `route66.outbox.leases.lost` | Counter | `{lease}` | None | Checkpoints or failure transitions refused because the lease or cursor changed |
| `route66.recovery.operations` | Counter | `{operation}` | `route66.outcome` | Handoffs, duplicates, claims, attempts, completions, quarantines, resumes, invalid records and lost leases |
| `route66.recovery.oldest_due` | Histogram | `s` | None | Time overdue of the oldest available recovery item on a nonempty sweep |
| `route66.saga.recovery` | Counter | `{operation}` | `route66.outcome` | Deferred, quarantined or resumed sends, executed deadlines, `deadline_deferred`, `deadline_quarantined`, `deadline_resumed` and lost leases |
| `route66.saga.retry_age` | Histogram | `s` | None | Elapsed time since the first failed saga send |
| `route66.query.duration` | Histogram | `s` | `route66.message.type`, `messaging.system`, `messaging.destination.name`, `error.type` | Time from registering the expected answer until the caller finishes, including publication and reply decoding. On failure, `error.type` records the exception observed by the caller. |
| `route66.admission.wait.duration` | Histogram | `s` | `messaging.system`, `messaging.destination.name` | Time waiting for broker admission, including rejected and cancelled calls. |
| `route66.admission.queued` | UpDownCounter | `{caller}` | `messaging.system`, `messaging.destination.name` | Callers waiting for capacity. |
| `route66.admission.inflight` | UpDownCounter | `{operation}` | `messaging.system`, `messaging.destination.name` | Admitted operations awaiting disposal. |
| `route66.admission.available` | UpDownCounter | `{permit}` | `messaging.system`, `messaging.destination.name` | Free concurrency permits for the current circuit state. |
| `route66.admission.rejected` | Counter | `{operation}` | `messaging.system`, `messaging.destination.name`, `route66.reason` | Rejected admissions. |
| `route66.circuit.transitions` | Counter | `{transition}` | `messaging.system`, `messaging.destination.name`, `route66.state` | Circuit transitions to open, probing or closed. |
| `route66.broker.throttled` | Counter | `{operation}` | `messaging.system`, `messaging.destination.name` | Broker throttling responses. |
| `route66.rabbitmq.channel.rental.duration` | Histogram | `s` | – | Time to acquire an exclusive publishing channel. |
| `route66.rabbitmq.channels.created` | Counter | `{channel}` | – | Publishing channels created by the pool. |
| `route66.rabbitmq.channels.discarded` | Counter | `{channel}` | – | Publishing channels discarded by the pool. |
| `route66.rabbitmq.channels.rented` | Counter | `{rental}` | – | Publisher channel rentals. |
| `route66.rabbitmq.channels.in_use` | UpDownCounter | `{channel}` | – | Outstanding publisher channel rentals. |
| `route66.receipts.purge.duration` | Histogram | `s` | `route66.feature` | Duration of one receipt purge page, including failures. |
| `route66.skipped_messages` | Counter | `{message}` | `route66.message.type`, `route66.skip_reason` (`already_handled`, `inbox_duplicate`, `filtered` or `stale`) | [Duplicates](#messages-delivered-more-than-once), endpoint exclusions and stale projection versions. Recovery can still retry pending saga sends. |
| `route66.saga.conflicts` | Counter | `{conflict}` | `route66.saga.name` | Saga steps run again because another message changed the saga first |
| `route66.saga.skipped_messages` | Counter | `{message}` | `route66.saga.name`, `route66.saga.skip_reason` (`already_handled`, `not_running` or `instance_changed`) | Messages a saga skipped |
| `route66.observation.available` | ObservableGauge | `1` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | One if the current reading is usable. Minimum across replicas detects a missing reporter. |
| `route66.observation.stale` | ObservableGauge | `1` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | One after expiry. Use maximum to detect an expired sample. |
| `route66.observation.age` | ObservableGauge | `s` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Time since the last successful observation. Use maximum. |
| `route66.receiver.active` | ObservableGauge | `1` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | One for an active local subscription. Sum across replicas. |
| `route66.receiver.receive_fault` | ObservableGauge | `1` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | One while an active processor reports persistent receive failures, including the recovery grace period. |
| `route66.receiver.consecutive_errors` | ObservableGauge | `{error}` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Consecutive receive errors since the last positive receive evidence. |
| `route66.receiver.callbacks` | ObservableGauge | `{callback}` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Active callbacks. Sum across replicas. |
| `route66.worker.last_success_age` | ObservableGauge | `s` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Seconds since a completed sweep, including empty sweeps. Use maximum by role. |
| `route66.worker.last_progress_age` | ObservableGauge | `s` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Seconds since useful work. Compare with eligible work before alerting. |
| `route66.worker.attempts` | ObservableCounter | `{attempt}` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Worker attempts since startup. Sum rates per replica. |
| `route66.worker.lease_losses` | ObservableCounter | `{lease}` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Lease losses since startup. Sum rates per replica. |
| `route66.receipts.purged` | ObservableCounter | `{receipt}` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Completed purges since startup, in receipts. Sum rates per replica. |
| `route66.work.due` | ObservableGauge | `{item}` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Eligible items. Future schedules are excluded. |
| `route66.work.oldest_due_age` | ObservableGauge | `s` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Age of the oldest eligible item. |
| `route66.work.quarantined` | ObservableGauge | `{item}` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Items awaiting intervention. |
| `route66.work.leased` | ObservableGauge | `{item}` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Items under lease. |
| `route66.work.eligible_retries` | ObservableGauge | `{item}` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Retries eligible now. |
| `route66.work.oldest_retry_age` | ObservableGauge | `s` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Age from the oldest eligible retry time. |
| `route66.work.oldest_overdue_schedule_age` | ObservableGauge | `s` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Age from the original scheduled due time. |
| `route66.receipts.expired` | ObservableGauge | `{receipt}` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Receipts awaiting cleanup. |
| `route66.receipts.oldest_expired_age` | ObservableGauge | `s` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Seconds since the oldest eligible receipt expired. |
| `route66.work.estimated` | ObservableGauge | `1` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | One for a bounded estimate. |
| `route66.broker.backlog` | ObservableGauge | `{message}` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Native queue or subscription backlog from a host monitor. |
| `route66.broker.dead_letters` | ObservableGauge | `{message}` | [Operations dimensions](src/Late4dTrain.Route66.Operations/README.md#measurement-contract) | Native dead-letter depth from a host monitor. |

- **Processing and settlement** — Use `route66.settlements` to distinguish the processing result (`handled`, `rejected` or `failed`) from the local settlement outcome (`succeeded`, `failed` or `cancelled`). Prefer the configured logical endpoint ID. Unnamed receivers use the configured queue or subscription path. RabbitMQ operations are `ack`, `requeue` and `reject`. Service Bus operations are `complete`, `abandon` and `dead_letter`. A local failure can leave the broker outcome uncertain. Route66 propagates the exception without making a second settlement attempt.
- **Failure diagnosis** — The process span records the same result, operation and outcome. A failed settlement sets `error.type` on that span and the process duration metric to the settlement exception type. The span keeps an earlier processing error under `route66.processing.error.type`. After successful settlement, `error.type` still indicates a rejection (`route66.rejected`) or a processing exception. An idle receiver can be healthy. Inspect [RabbitMQ supervision](src/Late4dTrain.Route66.RabbitMq/README.md#receiver-supervision) and [Service Bus lifecycle](src/Late4dTrain.Route66.AzureServiceBus/README.md#receiver-lifecycle) independently of message counts.
- **Buckets:** the histograms advise the bucket boundaries the conventions recommend, from 5 ms to 10 s.
- **One meter per service provider:** where `AddMetrics()` registered an `IMeterFactory`, Route66 creates its meter through it, so separate service providers in one process keep their measurements apart. The Generic Host and ASP.NET Core call `AddMetrics()` for you.
- **Saga keys aren't attributes:** they'd make too many distinct values.

**Without dependency injection:** `HandlerRunner`, the transports and the receive loops take a `Route66Metrics`, defaulting to `Route66Metrics.Shared`.

**Your own transport:** `MessageSendTelemetry.RecordAsync` and `MessageProcessTelemetry.Start` record the same spans and metrics the built-in transports do.

**Stability:** OpenTelemetry's messaging conventions are still marked Development. If they rename something, Route66 will follow.

## Message format (CloudEvents)

Broker transports send every message as a [CloudEvents 1.0](https://github.com/cloudevents/spec/blob/main/cloudevents/spec.md) event in binary content mode: the body is the serialized message, and the event attributes travel as message properties. Consumers can read them with any CloudEvents library, in any language, without knowing Route66 or .NET type names.

| Attribute | Value | Azure Service Bus | RabbitMQ |
|---|---|---|---|
| `specversion` | `1.0` | `cloudEvents_specversion` | `cloudEvents_specversion` |
| `id` | A new GUID for every send | `cloudEvents_id` and `MessageId` | `cloudEvents_id` and `message_id` |
| `source` | `Source`, see below | `cloudEvents_source` | `cloudEvents_source` |
| `type` | The message type name, see below | `cloudEvents_type` | `cloudEvents_type` and `type` |
| `time` | Supplied occurrence time or the original send time. Omitted when unknown on replay | `cloudEvents_time`, an AMQP timestamp | `cloudEvents_time`, an RFC 3339 string and `timestamp` in whole seconds |
| `subject`, `dataschema` | Optional subject and schema identifier | `cloudEvents_subject`, `cloudEvents_dataschema` | Same headers |
| `streamkey`, `sequence` | A stream and its positive version | `cloudEvents_streamkey`, `cloudEvents_sequence` and optional `SessionId` | `cloudEvents_streamkey`, `cloudEvents_sequence` |
| [Extensions](src/Late4dTrain.Route66.Core/README.md#event-contracts-and-metadata) | Bounded string fields, allowlisted per endpoint | `cloudEvents_<name>` | Same headers |
| `datacontenttype` | The serializer's `ContentType`, e.g. `application/json` | `ContentType` | `content_type` |
| `correlationid` | The conversation's correlation ID; see [Correlation and causation](#correlation-and-causation) | `cloudEvents_correlationid` and `CorrelationId` | `cloudEvents_correlationid` and `correlation_id` |
| `causationid` | The id of the message being handled when this one was sent; left out otherwise | `cloudEvents_causationid` | `cloudEvents_causationid` |
| `traceparent` | The W3C trace context of the span that sent the message; left out when nothing was traced | `cloudEvents_traceparent` | `cloudEvents_traceparent` |
| `tracestate` | Its W3C trace state, when there is one | `cloudEvents_tracestate` | `cloudEvents_tracestate` |

- On Service Bus, the `cloudEvents_` names are application properties, as the CloudEvents [AMQP binding](https://github.com/cloudevents/spec/blob/main/cloudevents/bindings/amqp-protocol-binding.md) specifies. Setting `MessageId` too means [duplicate detection](https://learn.microsoft.com/azure/service-bus-messaging/duplicate-detection) works on queues and topics that have it turned on.
- RabbitMQ speaks AMQP 0-9-1, which has no CloudEvents binding, so it uses the same names as headers. RabbitMQ's own properties are set as well, for tools that read those.
- `correlationid` and `causationid` come from the CloudEvents [Correlation extension](https://github.com/cloudevents/spec/blob/main/cloudevents/extensions/correlation.md).
- When receiving, both prefixes the AMQP binding allows are read, `cloudEvents_` and `cloudEvents:`, so CloudEvents from other producers can be received too. A message without `correlationid` starts its own conversation.
- `traceparent` and `tracestate` come from the CloudEvents [Distributed Tracing extension](https://github.com/cloudevents/spec/blob/main/cloudevents/extensions/distributed-tracing.md). They let the receiver continue the sender's trace, whatever sent the message; see [Tracing and metrics](#tracing-and-metrics). The Service Bus and RabbitMQ client libraries add trace headers of their own when their tracing is on, and those are left alone.

**Reading a CloudEvent from another producer** is deliberately forgiving, since Route66 isn't always the sender:

| Attribute | Missing | Wrong |
|---|---|---|
| `type` | Rejected: there's no way to tell what it is | — |
| `id` | The broker's own message ID is used; rejected only if that's missing too | — |
| `specversion` | Accepted | Anything but `1.0` is rejected |
| `correlationid` | The message's own ID, so it starts its own conversation | — |
| `time` | The time it was received | Unparseable values are treated as missing |
| `datacontenttype` | Accepted | A different media type is rejected |

Both prefixes the AMQP binding allows are read, `cloudEvents_` and `cloudEvents:`, though Route66 sends the first.

### Naming message types

The `type` attribute is the message's contract name. CloudEvents recommends a reverse-DNS prefix, such as `com.late4dtrain.dinner_is_ready`. Each message type sent through a broker is named by the first of these that applies:

| | Set with | `DinnerIsReady` is sent as |
|---|---|---|
| 1 | `[MessageType("…")]` on the message type | `com.late4dtrain.dinner.ready.v1` |
| 2 | `MessageTypePrefix` in `AddRoute66`: the prefix, then the class name in snake_case | `com.late4dtrain.dinner_is_ready` |
| 3 | Neither: the full .NET name, without the assembly | `Dinners.Events.DinnerIsReady` |

Set the prefix once, like `Source`:

```csharp
services.AddRoute66(options =>
{
    options.MessageTypePrefix = "com.late4dtrain";
    // transports…
});
```

The prefix names every message type without having to touch each class, but the name still follows the class: renaming `DinnerIsReady` changes what consumers receive. For contracts that must outlive refactoring, or that carry a version, name the type explicitly. The attribute overrides the prefix:

```csharp
[MessageType("com.late4dtrain.dinner.ready.v1")]
public sealed record DinnerIsReady(Guid DinnerId) : IEvent;
```

- The class name loses its namespace, so `Orders.Created` and `Invoices.Created` would both be `com.late4dtrain.created`. Two message types sent through brokers can't share a name. Route66 checks this when the router is built, and asks you to name one of them with `[MessageType]`. Direct messages are never named, so they can't clash.
- Acronyms and digits stay together: `HTTPDinnerRequested` becomes `http_dinner_requested`, and `DinnerIsReadyV2` becomes `dinner_is_ready_v2`.
- The attribute isn't inherited, because a derived message is a different message type.

### Setting the source

`source` identifies the application that sent a message; together with `id`, it identifies the message uniquely. Set it once, in any `AddRoute66` call:

```csharp
services.AddRoute66(options =>
{
    options.Source = new Uri("https://late4dtrain.com/dinners");
    // transports…
});
```

Without it, the entry assembly's name is used as a relative URI, URL-escaped; where there's no entry assembly, such as under a test runner, the app domain's friendly name is used instead. CloudEvents recommends an absolute URI, so set it for anything beyond local development.

Set it explicitly if you use [`RememberHandledMessages`](#messages-delivered-more-than-once): its cache keys contain the source, so a source that changes between hosts — `dotnet run` and `dotnet test` differ — quietly empties the window of remembered messages.

### Correlation and causation

Every message has three IDs, all set by Route66 rather than declared on the message type:
- an ID of its own;
- a correlation ID shared by every message in one conversation;
- a causation ID naming the message that led to it.

Message and correlation IDs must contain nonblank, well-formed Unicode text without control characters. The same rule applies to a supplied causation ID. Route66 preserves the exact text, including case and Unicode composition. On AMQP input, only an absent correlation attribute falls back to the message ID. Invalid identifiers fail before handling or durable capture. An invalid outgoing identity in `MessageScope` raises `InvalidOperationException` before serialization.

| A message sent | `correlationid` | `causationid` |
|---|---|---|
| While a handler runs or through its message context | The handled message's correlation ID | The handled message's ID |
| Inside `MessageScope.BeginConversation(id)` | `id` | None |
| Anywhere else | Its own ID: it starts a new conversation | None |

Continuing the conversation needs no explicit action. It works however the handler sends: through its context, through an injected `IEventRouter`, or from a service several calls deeper:

```csharp
public async Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
{
    // make dinner…
    await context.PublishAsync(new DinnerIsReady(context.Message.DinnerId), cancellationToken);
    // DinnerIsReady carries MakeDinner's correlation ID, and MakeDinner's ID as its causation ID.
}
```

- **How:** while a handler runs, its message is the current `MessageScope`, which flows through `await`. `MessageScope.Current` lets code that isn't a handler read the conversation, for example to add it to log entries.
- **Background work.** A hosted service draining an independent queue does not inherit the handler's `MessageScope`. While the service provider is alive, the built-in `MessageContext<T>` can restore correlation and causation for a later send. It cannot extend the handler's transaction or the lifetime of its scoped services.
- **Transactional sends.** In an [Outbox handler](src/Late4dTrain.Route66.Outbox/README.md#transaction-boundary), await every `SendAsync` and `PublishAsync` before returning. A child task that inherited the Outbox capture gets `InvalidOperationException` if it sends through the same router after capture closes. An independent worker sends outside that transaction. To run work after commit, send a command from the handler and let the command's recipient do the work.
- **Entry points:** to join a conversation that started outside the application, for example one named by an incoming HTTP header, begin it explicitly:
  ```csharp
  using (MessageScope.BeginConversation(correlationIdFromRequest))
  {
      await commandRouter.SendAsync(new MakeDinner(dinnerId));
  }
  ```
- **Scheduled messages** join the conversation in which they were scheduled. The two `CancelScheduled…` methods send no message and open no conversation.
- **Direct IDs:** direct messages get IDs too. They never leave the process, so outside it they appear only as the cause of the broker messages they lead to.

### Serialization

Broker transports use [`SystemTextJsonMessageSerializer`](src/Late4dTrain.Route66.Serialization.SystemTextJson/README.md) by default. Its System.Text.Json options are independent of ASP.NET Core configuration.

| | What goes on the wire |
|---|---|
| Property names | The .NET names, unchanged: `{"DinnerId":"…","Dish":"Risotto"}`, not `dinnerId` |
| Reading them back | Case-sensitive. A `dish` property doesn't fill `Dish`; the property keeps its default, and nothing is thrown. |
| Enums | Numbers, so `Spice.Hot` is `1`. Renumbering an enum changes the meaning of messages already in a queue. |
| `null` | Written |

Contract attributes such as `[JsonPropertyName]` apply. To supply custom `JsonSerializerOptions`, implement `IMessageSerializer`.

**Serialize the message's own type, not an interface.** The serializer works from the static type it's called with, which is the type you pass to `SendAsync`, `PublishAsync` or `QueryAsync`:

```csharp
await router.SendAsync(new MakeDinner(id, "Risotto"));   // {"DinnerId":"…","Dish":"Risotto"}

ICommand command = new MakeDinner(id, "Risotto");
await router.SendAsync(command);                          // {} — and typed "…Abstractions.Messages.ICommand"
```

The second sends an empty body under the interface's name, and no route matches it either. Dispatching from a `List<ICommand>`, or from a variable the compiler widened, does this silently. Keep the concrete type, or call through a generic method that preserves it.

**Custom serializers** return text. Route66 encodes it as UTF-8 and sends `IMessageSerializer.ContentType` as `datacontenttype`. A receiver rejects a different media type. An absent content type is accepted and parameters are ignored, so `application/json; charset=utf-8` matches `application/json`.

Set `Serializer` inside each transport's callback; it applies to that `UseAzureServiceBus` or `UseRabbitMq` call's routes. Direct messages are never serialized, so no serializer is involved.

---

## Routing constraints and error behaviour

| Scenario | Result |
|---|---|
| Command or query with no registered handler | `InvalidOperationException` thrown at `AddRoute66` time |
| Command or query with more than one registered handler | `InvalidOperationException` thrown at `AddRoute66` time |
| Event with no registered handlers | Route is created; `PublishAsync` completes silently |
| Event with multiple registered handlers | Each is invoked in turn, until one throws |
| Dispatching a message type with no registered **route** | `InvalidOperationException` thrown at dispatch time |
| Scheduling with a negative delay | `ArgumentOutOfRangeException` thrown when scheduling |
| Cancelling with a `null` ID | `ArgumentNullException` thrown when cancelling |
| Cancelling a message that can't be withdrawn | `false` returned; nothing thrown |
| Same message type routed by more than one transport | `InvalidOperationException` thrown at `AddRoute66` time |
| Two brokered message types with the same type name | `InvalidOperationException` thrown when the router is first resolved |
| A query sent over a broker gets no answer within `QueryTimeout` | `QueryTimeoutException` (a `TimeoutException`) thrown from `QueryAsync` |
| A query sent over a broker fails in the answering application | `QueryFailedException` thrown from `QueryAsync`, with the answering handler's error type and message |
| A Service Bus query route without an `AnswerQueue` | `InvalidOperationException` thrown at `AddRoute66` time |

Error messages follow the pattern:

```
No route found for command type <FullName>
No route found for query type <FullName>
No route found for event type <FullName>
No command handler registered for command type <FullName>
No query handler registered for query type <FullName>
Multiple command handlers registered for command type <FullName>. Exactly one handler is required.
Multiple query handlers registered for query type <FullName>. Exactly one handler is required.
Message types <FullName> and <FullName> are both named "<type name>". Give one of them its own name with [MessageType].
Multiple routes registered for command type <FullName>. Exactly one route is required.
```

These throw `InvalidOperationException`. A few arguments are checked separately, and throw `ArgumentException` or `ArgumentOutOfRangeException` where they're passed:

| Argument | Rejected when |
|---|---|
| `RememberHandledMessages(window)` | `window` isn't positive |
| `ScheduleSendAsync`/`SchedulePublishAsync(message, delay)` | `delay` is negative. The `DateTimeOffset` overload has no such check: a time in the past delivers at once. |
| `CancelScheduledSendAsync`/`CancelScheduledPublishAsync(id)` | `id` is null |
| `MessageScope.BeginConversation(correlationId)` | `correlationId` is empty or whitespace |
| `[MessageType("")]` | the name is empty |

## Testing your handlers

The assertions below use [Shouldly](https://shouldly.org/). Add `using Shouldly;` to your test file.

A handler is an ordinary class that takes a context, so there's nothing to mock away and no test host to start. There are three ways in, depending on how much of Route66 you want in the test.

**One handler, on its own.** Build the context yourself. `MessageMetadata` gives the handler its IDs, and the router you pass records what the handler sends:

```csharp
var sent = new List<ICommand>();
var context = new MessageContext<OrderDinner>(
    new OrderDinner(dinnerId, "Risotto"),
    new MessageMetadata("message-1", "conversation-1", causationId: null),
    new RecordingRouter(sent));

await new OrderDinnerHandler().HandleAsync(context);

sent.ShouldHaveSingleItem().ShouldBeOfType<CookDinner>();
```

`RecordingRouter` is yours: implement `IRoute66Router` and record the calls you assert on, throwing `NotSupportedException` from the rest. For a query handler, build a `QueryContext<TQuery>` the same way; it only needs an `IQueryRouter`.

**A chain of handlers, through the container.** Register the handlers, route them through Direct, and dispatch. Each message reaches its handler exactly as it would in production, including the conversation:

```csharp
var services = new ServiceCollection();
services.AddSingleton<Board>();
services.AddTransient<ICommandHandler<OrderDinner>, OrderDinnerHandler>();
services.AddTransient<ICommandHandler<CookDinner>, CookDinnerHandler>();
services.AddRoute66(route66 => route66.UseDirect(direct =>
{
    direct.Send<OrderDinner>();
    direct.Send<CookDinner>();
}));

await using var provider = services.BuildServiceProvider();

using (MessageScope.BeginConversation("table-12"))
{
    await provider.GetRequiredService<ICommandRouter>().SendAsync(new OrderDinner(dinnerId, "Risotto"));
}
```

`OrderDinnerHandler` sends `CookDinner` through its context, so the second handler runs inside the first, and both see `CorrelationId` `table-12`. This is also how to test that your `AddRoute66` wiring is right: a missing handler or a message type routed twice throws here, at registration, exactly as it would at startup.

**A message type a broker would carry** can be routed through Direct in the test instead, so one test covers the handler without a broker. The handler can't tell the difference: the same `HandlerRunner` runs it either way. What that doesn't cover is the broker itself — serialization, settlement, redelivery — so keep a few tests against a real broker for those; see [Running the tests](#running-the-tests).

**A saga** needs a store. The in-memory one is enough, and `ISagaStateStore` reads the state back:

```csharp
services.AddRoute66(route66 =>
{
    route66.UseDirect(direct => direct.Publish<DinnerOrdered>());
    route66.UseSagas(sagas =>
    {
        sagas.UseInMemoryStore();
        sagas.Add<DinnerSaga, DinnerState>().Named("dinner").StartsWith<DinnerOrdered>(message => message.DinnerId);
    });
});

await using var provider = services.BuildServiceProvider();
await provider.GetRequiredService<IEventRouter>().PublishAsync(new DinnerOrdered(dinnerId, "Ramen"));

var stored = await provider.GetRequiredService<ISagaStateStore>().FindAsync("dinner", dinnerId.ToString());
var state = JsonSerializer.Deserialize<DinnerState>(stored!.State!);
state.ShouldNotBeNull().Dish.ShouldBe("Ramen");
```

For a terminal step, assert that the record disappears after the last message is delivered. If sending fails, the store retains the unsent messages with a null `State`. Test both [explicit completion and cancellation](src/Late4dTrain.Route66.Sagas/README.md#finish-or-cancel-from-a-handler) and [automatic terminal mappings](src/Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/README.md#automatic-completion-and-cancellation).

**Time** comes from the `TimeProvider` in the container, both for a delay's due time and for the Direct scheduler's wait. Register `Microsoft.Extensions.TimeProvider.Testing`'s `FakeTimeProvider` as `TimeProvider` and a test can `Advance` past a scheduled message's delay instead of waiting for it. That's how this repository's own scheduling tests run.

---

## Running the tests

With Docker Desktop running Linux x64 containers, Git and Python 3.11+, run both container suites from the repository root after accepting [both SQL image licences](build/local-certification.md).

```sh
python -B .github/scripts/container_tests.py both --accept-sql-server-eula --accept-azure-sql-eula
```

The command builds and tests the Release solution, cleans up, then runs Azure SQL compatibility in a fresh environment. It requires no Azure account.

From the repository root, use the .NET 10 SDK. The solution includes the libraries, all eleven test projects and the demos.

For the [Phase 9A local certification exercise](build/local-certification.md), use the separate runner. It builds a private package feed, verifies provider coverage, runs crash and rollback drills, checks local monitoring and reconciles load against observed effects. Its default profile leaves capacity and long-duration memory certification open. It has no live Azure mode.

```sh
dotnet build src/Route66.slnx --configuration Release
dotnet test src/Route66.slnx --configuration Release --filter "Category!=Integration"
dotnet format src/Route66.slnx --verify-no-changes --no-restore
```

The [Component tests workflow](.github/workflows/component-tests.yml) runs on pull requests, pushes to `main` and manual dispatches. Its fast job checks the package graph, Python tooling and all eleven test projects without services. It then runs the [package smoke test](#verifying-packages-locally) using the restored dependencies.

Every PR and every push to `main` get [two isolated container jobs](build/local-certification.md#container-checks-on-pull-requests). One runs the full Release solution with SQL Server, PostgreSQL, MongoDB, RabbitMQ, Azurite and a Service Bus simulator. The other runs SQL provider cases against the Azure SQL Database container. Each job verifies individual SQL test cases, theory variants and fixtures against its own results. Both run without Azure access or published host ports. Each job explicitly accepts the terms for its own SQL image. To [reproduce a job](build/local-certification.md#reproduce-a-job) on Linux, use a non-root account with Docker access. Raw test reports and service settings stay private. The **PR and main checks** job requires the appropriate component job and evidence from both container runs. PRs also run offline [Terraform validation](.github/workflows/terraform-azure-plan.yml). Neither event provisions Azure resources.

To run the release tooling checks from the repository root, use Python 3.11 or later.

```sh
python -B .github/scripts/release.py check
python -B -m unittest discover -s .github/scripts -p 'test_*.py' -v
```

Mark tests that require an external service with `[Trait("Category", "Integration")]` on the test class or method. The full integration workflow runs both categories. Keep in-memory cases in the component suite.

For a focused run, each test project has its own guide.

| Project | What it checks |
|---|---|
| [Core](src/Late4dTrain.Route66.Core.Tests/README.md) | Routing, CloudEvents, query answers, diagnostics and configuration |
| [Direct](src/Late4dTrain.Route66.Direct.Tests/README.md) | Handler scopes, registration, scheduling and cancellation |
| [Service Bus](src/Late4dTrain.Route66.AzureServiceBus.Tests/README.md) | Queues, subscriptions, queries, settlement and mixed routing |
| [RabbitMQ](src/Late4dTrain.Route66.RabbitMq.Tests/README.md) | Publishing, bindings, acknowledgements, delayed delivery and replies |
| [Sagas](src/Late4dTrain.Route66.Sagas.Tests/README.md) | Lifecycle, conflicts, duplicate handling, resending and store contracts |
| [Inbox](src/Late4dTrain.Route66.Inbox.Tests/README.md) | Concurrent deliveries, enlisted writes, cancellation, restart, retention and cache interaction |
| [Outbox](src/Late4dTrain.Route66.Outbox.Tests/README.md) | Transaction rollback, duplicate receipts, leased dispatch and recovery after restart |
| [EF Core outbox](src/Late4dTrain.Route66.Outbox.EntityFrameworkCore.Tests/README.md) | Explicit transaction checks, EF writes, whole-transaction retries and duplicate producer reservations |
| [Incoming recovery](src/Late4dTrain.Route66.Recovery.Tests/README.md) | Handoff, endpoint replay, store restarts, lease fencing, quarantine, resume and retention |
| [Operations](src/Late4dTrain.Route66.Operations.Tests/README.md) | Health transitions, bounded polling, alert data, authorisation, HTTP limits and durable resume after restart |
| [Performance](perf/README.md) | Workload configuration, measurements and performance reports |

For the full suite, supply the variables below privately in the test process environment. Use isolated test resources. Fixtures create entities and write data, and some store tests leave schema objects behind. Run the unfiltered command and check executed, failed and skipped counts. Missing provider settings can skip integration cases.

```sh
dotnet test src/Route66.slnx --configuration Release
```

| Variable | Tests |
|---|---|
| `ROUTE66_RABBITMQ_CONNECTION_STRING` | RabbitMQ broker tests (RabbitMQ 4.4 or later) |
| `ROUTE66_SERVICEBUS_CONNECTION_STRING` | Service Bus namespace tests (Standard tier, with the Manage claim) |
| `ROUTE66_SQLSERVER_CONNECTION_STRING`, `ROUTE66_POSTGRESQL_CONNECTION_STRING`, `ROUTE66_MONGODB_CONNECTION_STRING`, `ROUTE66_AZURE_TABLES_CONNECTION_STRING` | Saga stores and the SQL and MongoDB recovery providers |
| `ROUTE66_SQLSERVER_CONNECTION_STRING`, `ROUTE66_POSTGRESQL_CONNECTION_STRING` | Inbox, outbox and EF Core tests against the matching relational store |
| `ROUTE66_INBOX_MONGODB_CONNECTION_STRING` | MongoDB inbox integration tests on a replica set or transaction-capable cluster |
| `ROUTE66_OUTBOX_MONGODB_CONNECTION_STRING` | MongoDB outbox integration tests on a replica set or transaction-capable cluster |

A single-node MongoDB replica set in Docker supports the inbox and outbox transactions. Start MongoDB with `--replSet`, initialize the replica set and wait for the node to become primary. Set each MongoDB variable for the suites you want to run. All three can use the same isolated replica set. An unset variable skips that suite's MongoDB tests.

For a fully local run, use [the Service Bus simulator](src/Late4dTrain.Route66.AzureServiceBus.Tests/README.md#test-against-a-local-simulator) and Azurite. Append `--logger trx --results-directory <fresh-directory>` to the Release test command. With all providers enabled, run `python -B .github/scripts/verify_azure_test_results.py <fresh-directory> --integration --sql-server`. Omit `--azurite` here because it would exclude the Service Bus checks.

The [integration workflow](.github/workflows/integration-tests.yml) runs `src/Route66.slnx` in Release mode. Start it manually from `main` in Actions for a rehearsal without publication. The Azure option defaults to off. After [Azure setup and recovery](deploy/azure/terraform/README.md), select both Azure and SQL Server for a live run. Each approved prerelease and stable release tag also requires its own full live run. Detailed test output stays off the public log.

- RabbitMQ, PostgreSQL, MongoDB and optionally SQL Server run in containers.
- The [live workflow](deploy/azure/terraform/README.md) runs SQL Server, PostgreSQL, MongoDB, RabbitMQ and their tests inside one temporary Azure Container Instances group. A separate GitHub runner tests real Service Bus and Azure Tables with short-lived managed identity tokens. No inbound database ports are exposed. Every attempt requires fresh results, verified teardown and artifact deletion.
- With Azure disabled, the workflow uses Azurite for Azure Tables and skips the Service Bus namespace tests.
- [Result verification](.github/scripts/verify_azure_test_results.py) checks required TRX suites for the chosen services. It covers RabbitMQ, PostgreSQL, the three MongoDB suites and Azure Tables. It also checks Service Bus when Azure is enabled and SQL Server when selected.

## Releasing

One tag releases **all 35 packages** at the same [semantic version](https://semver.org), even for a change to one provider. Choose the version bump for the most significant change across the library. Merging a PR into `main` does not publish anything.

| GitHub tag | NuGet version | Release type |
|---|---|---|
| `v1.0.0-pre` | `1.0.0-pre` | Prerelease |
| `v1.0.0-pre.1` | `1.0.0-pre.1` | Next prerelease |
| `v1.0.0` | `1.0.0` | Stable, requires a separate tag |

The leading `v` belongs only to the tag. The workflow also accepts other SemVer prerelease suffixes such as `-beta.1`. Each of the three numeric components must fit the SDK's generated assembly version (0–65534). Component tags and build metadata such as `+build.1` are unsupported.

The 25 components below document package boundaries. The dependency column includes transitive component dependencies. [Release planning](.github/scripts/release.py) checks the graph using `Route66Component` and `ProjectReference`. The architecture checks also cover linked shared source files and access to internal types.

| Component | Packages | Depends on |
|---|---|---|
| `core` | `Late4dTrain.Route66.Core`, `.Serialization.SystemTextJson`, `.Extensions.Microsoft.DependencyInjection` | |
| `direct` | `Late4dTrain.Route66.Direct`, `.Direct.Extensions.Microsoft.DependencyInjection` | `core` |
| `servicebus` | `Late4dTrain.Route66.AzureServiceBus`, `.AzureServiceBus.Extensions.Microsoft.DependencyInjection` | `core` |
| `rabbitmq` | `Late4dTrain.Route66.RabbitMq`, `.RabbitMq.Extensions.Microsoft.DependencyInjection` | `core` |
| `sagas` | `Late4dTrain.Route66.Sagas`, `.Sagas.Extensions.Microsoft.DependencyInjection` | `core` |
| `sagas-sqlserver` | `Late4dTrain.Route66.Sagas.SqlServer` | `sagas`, `core` |
| `sagas-postgresql` | `Late4dTrain.Route66.Sagas.PostgreSql` | `sagas`, `core` |
| `sagas-mongodb` | `Late4dTrain.Route66.Sagas.MongoDb` | `sagas`, `core` |
| `sagas-azuretables` | `Late4dTrain.Route66.Sagas.AzureTableStorage` | `sagas`, `core` |
| `inbox` | `Late4dTrain.Route66.Inbox`, `.Inbox.Extensions.Microsoft.DependencyInjection` | `core` |
| `inbox-sqlserver` | `Late4dTrain.Route66.Inbox.SqlServer` | `inbox`, `core` |
| `inbox-postgresql` | `Late4dTrain.Route66.Inbox.PostgreSql` | `inbox`, `core` |
| `inbox-mongodb` | `Late4dTrain.Route66.Inbox.MongoDb` | `inbox`, `core` |
| `outbox` | `Late4dTrain.Route66.Outbox`, `.Outbox.Extensions.Microsoft.DependencyInjection` | `core` |
| `outbox-sqlserver` | `Late4dTrain.Route66.Outbox.SqlServer` | `outbox`, `core` |
| `outbox-postgresql` | `Late4dTrain.Route66.Outbox.PostgreSql` | `outbox`, `core` |
| `outbox-mongodb` | `Late4dTrain.Route66.Outbox.MongoDb` | `outbox`, `core` |
| `outbox-efcore` | `Late4dTrain.Route66.Outbox.EntityFrameworkCore` | `outbox`, `core` |
| `recovery` | `Late4dTrain.Route66.Recovery`, `.Recovery.Extensions.Microsoft.DependencyInjection` | `core` |
| `recovery-sqlserver` | `Late4dTrain.Route66.Recovery.SqlServer` | `recovery`, `core` |
| `recovery-postgresql` | `Late4dTrain.Route66.Recovery.PostgreSql` | `recovery`, `core` |
| `recovery-mongodb` | `Late4dTrain.Route66.Recovery.MongoDb` | `recovery`, `core` |
| `operations` | `Late4dTrain.Route66.Operations`, `.Operations.Extensions.Microsoft.DependencyInjection` | `core` |
| `operations-recovery` | `Late4dTrain.Route66.Operations.Recovery` | `operations`, `recovery`, `core` |
| `operations-aspnetcore` | `Late4dTrain.Route66.Operations.AspNetCore` | `operations`, `core` |

### Release workflow

Before merging into `main`, review the PR and [verify component, container and offline Terraform results](deploy/azure/terraform/README.md#pr-execution-and-the-merge-check) on the current merge candidate. Both container suites run again on the push to `main`. Azure access is unnecessary for these checks. Complete the [one-time setup](#one-time-setup) and [Azure readiness audit](deploy/azure/readiness.md) before any live trial or release. Confirm the intended public version and exact merge commit. Pushing a release tag can incur Azure costs and publish publicly. For a package rehearsal use the [local instructions](#verifying-packages-locally).

Only a repository administrator may start or rerun a prerelease or stable release. GitHub [runs retries with the original actor's privileges](https://docs.github.com/en/actions/how-tos/manage-workflow-runs/re-run-workflows-and-jobs). The release gate verifies the current administrator permission of both the original actor and the person requesting a rerun before live tests and again after packaging. It stops if GitHub cannot confirm access.

1. **Plan.** The [release workflow](.github/workflows/release.yml) validates the tag and its ancestry. The [release gate](.github/scripts/release_gate.py) checks both PR workflows against the tested merge commit, its parents and the resulting tree. The exact tagged commit must have passed the component and container jobs on a push to `main`. The workflow rechecks this evidence after packaging. Missing, skipped, stale or incomplete required checks block the release. Branch rules govern PR approval. The tag workflow does not count PR reviews.
2. **Test.** Every prerelease and stable tag requires a fresh [live Azure run](.github/workflows/integration-tests.yml) on the tagged commit. The ACI provider suite, native Azure checks, identity checks, verified teardown and handoff deletion must all succeed before packaging. A manual run or an earlier tag cannot satisfy this requirement.
3. **Pack.** A job without publishing access packs each project using the shared SDK version. Verification checks each manifest, direct Route66 dependency, version and payload. It rejects extra files in the upload folder or inside any package or symbol archive. The job uploads one verified artifact.
4. **Publish.** The publishing job downloads the same artifact, checks its digest and package inventory, verifies the tag again and uses [Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing) to exchange the job's OIDC token for a short-lived NuGet key. Packages are pushed with their symbols in dependency order. No previous Route66 release is required.

NuGet publishes packages individually. If a push fails, stop and compare the feed with the original verified artifact. A duplicate is an error. Reconcile the published subset and any missing symbols before deciding whether to resume with the missing files or release a corrected version. Never move a release tag. Confirm every ID and version on the feed before announcing the release.

### Verifying packages locally

For [online vulnerability checks](build/dependency-audit.md), run `python -B .github/scripts/smoke_packages.py --audit-report artifacts/dependency-audit.json`. Component CI requires a complete audit of the solution and clean packed consumers and rejects unresolved high or critical findings. The standard job uploads a JSON report with the tested SDK, runtime, package coverage and findings. On PRs the standard job requires a non-empty head repository ID matching the base repository and human accounts for both the PR author and the event sender. [All other PRs](build/local-certification.md#fork-and-bot-isolation) run the same audit inside a disposable container and upload no artifact.

After restoring the solution, run the [package smoke test](.github/scripts/smoke_packages.py). It uses a shared synthetic prerelease version, the local NuGet cache for third-party packages and a temporary feed. Every Route66 package is the only Route66 package reference in at least one consumer. Additional consumers combine features and providers. The checks inspect the restored packages, versions, drivers, broker clients and hosting dependencies as well as the packaged assemblies, symbols and READMEs.

The test also runs a Direct application that sends a command, publishes an event and queries the result. It verifies that the application pulls in no optional Route66 features, broker clients, database drivers or hosting packages. No release tag is required and nothing is published.

```sh
python -B .github/scripts/smoke_packages.py
```

To rehearse the exact release locally in PowerShell, use a fresh directory. These commands do not create a Git tag, run a workflow or publish anything.

```powershell
$tag = 'v1.0.0-pre'
$lines = python -B .github/scripts/release.py plan $tag
if ($LASTEXITCODE -ne 0) { throw ($lines -join [Environment]::NewLine) }
$release = ConvertFrom-StringData -StringData ($lines -join [Environment]::NewLine)
$output = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([IO.Path]::GetRandomFileName())) -ErrorAction Stop
foreach ($project in $release.projects.Split(' ')) {
    dotnet pack $project --configuration Release "-p:Version=$($release.version)" --output $output.FullName
    if ($LASTEXITCODE -ne 0) { throw "Pack failed for $project" }
}
python -B .github/scripts/release.py verify $tag $output.FullName
if ($LASTEXITCODE -ne 0) { throw 'Release verification failed' }
```

### One-time setup

1. In GitHub, restrict the `nuget` deployment environment to the **Tag** rule `v*`. Do not add a branch rule. Store `NUGET_USER` there using the NuGet profile name. Keep long-lived API keys out of GitHub. The environment rule checks only the ref name and type. Use separate tag rules to let only repository administrators create `v*` tags and to block everyone from moving or deleting them.
2. In NuGet Trusted Publishing, create one **GitHub Actions** policy for the intended package owner. Enter repository owner `late4dtrain`, repository `route66`, workflow file `release.yml` and environment `nuget`. Select **Push new packages and package versions**. Leave unlisting, relisting and staging disabled. Enter `Late4dTrain.Route66.*` as the only entry in **Glob Patterns and Packages**.

   The wildcard covers all 35 current packages and future IDs under the same prefix. The release workflow pushes only the verified packages in its plan. Review new or renamed IDs in the PR and check policy activity and package ownership before every release.
3. Follow [GitHub Actions setup](deploy/azure/terraform/README.md#github-actions-setup) for the separate tag-only `azure-release` environment, one-time identity settings and restricted access to the existing state container. Once enabled, a protected tag requests publication. The checks decide the outcome automatically.
4. After CI licence approval, set `ROUTE66_CI_SQL_SERVER` and `ROUTE66_RELEASE_SQL_SERVER` to `true` for release tests. Running them means accepting [the SQL Server container's licence terms](https://go.microsoft.com/fwlink/?linkid=857698).

## Licence

Route66 is distributed under the [MIT licence](LICENSE). Every NuGet package declares the `MIT` licence expression and includes the full licence text. The [package smoke test](.github/scripts/smoke_packages.py) checks both against the packaged files.

## Project structure

The [solution](src/Route66.slnx) groups projects by component. The [package index](#packages) links to each library’s guide. The [test project index](#running-the-tests) and [demo index](demo/README.md) cover the test and application projects. The [load driver](perf/README.md) and its test project consume the public packages from the solution. Both are non-packable and sit outside the release graph.

### Project separation

**Could an application remove the optional package without changing Core or shared DI?** Check both the [dependency graph](#package-dependencies) and the code that makes decisions. A switch in Core for each combination of installed features couples those features even if their projects never reference each other.

| Change | Where it belongs | Dependency rule |
|---|---|---|
| Dispatch order, handler scopes, cancellation, retries and delivery identity | `Core` | Express shared behaviour through contracts that work with every optional feature absent. |
| Route registration, validation and policy selection | Shared `Extensions.Microsoft.DependencyInjection` | Reference Core. Select registered policies by message contract and keep feature-specific configuration in the feature's registration project. |
| Receipt semantics, outgoing batches or saga lifecycle | `Inbox`, `Outbox` or `Sagas` | Each runtime references only Core among Route66 projects. Keep its store contracts and in-memory implementation here. |
| Feature configuration, service lifetimes and hosted workers | The feature's `.Extensions.Microsoft.DependencyInjection` project | Reference the feature runtime and shared DI. Let the application choose the store. |
| Database driver, database settings, schema, locking, enlistment and provider registration | The feature's provider project, such as `Inbox.PostgreSql` | Reference its own runtime and feature DI. Keep other drivers and sibling providers out of the package. |
| Bridge to a caller-owned EF Core transaction | `Outbox.EntityFrameworkCore` | Use Outbox's public staging API and EF Core Relational. Keep the choice of driver in the application. |
| Defer broker deliveries | `Recovery`, its DI and provider packages | The runtime owns retry decisions and operator actions. Each transport owns settlement and dead-letter import. |
| Broker protocol, entity management and settlement | The transport project | Keep broker decisions local to the transport. Put its registration in the matching DI project. |

For example, a new Inbox provider implements `IInboxStore` and exposes `Use…Store` from its own package. It can implement `IInboxReceiptLookup` for read-only checks and register a scoped session proxy for enlisted writes. An application using only the in-memory store should still install and run without the new driver. Share small, proven ADO.NET helpers through [linked source](src/Shared/Relational/) when two providers need the same behaviour.

For new execution behaviour, start with the [public extension points](src/Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/README.md#execution-and-persistence-extensions). One policy can own the transaction around the complete handler group. Independent recovery participants run in registration order. Keep outgoing capture separate so that a committed receipt can skip ordinary work while pending sends still recover.

The [architecture tests](.github/scripts/tests/test_architecture.py) specify the allowed direct dependencies and release components independently of the project files. They also check which providers may compile each shared source file. The [release verifier](.github/scripts/release.py) compares packed dependencies with project references, and the [consumer builds](.github/scripts/smoke_packages.py) check the dependencies NuGet actually installs. Run all three checks when a dependency changes.

**Before merging a boundary change**

1. Review the project references and the resulting NuGet dependencies. Keep production `InternalsVisibleTo` access within a single release component. Use public contracts across components.
2. Add a boundary test in [`.github/scripts/tests/test_architecture.py`](.github/scripts/tests/test_architecture.py) for any new dependency rule. For a new feature, cover both enabled and absent cases, including a check that unselected handlers never resolve its store.
3. Add new projects to the solution and assign their release components. Run [the package checks](#verifying-packages-locally) and verify that a clean consumer installs only the selected provider's driver. Update the diagram and installation examples with the same change.

### Source layout

Selected entry points under `src/`

```
Late4dTrain.Route66.Core/
  Abstractions/
    Messages/     IMessage, ICommand, IEvent, IQuery<TResult>
    Handlers/     ICommandHandler<>, IEventHandler<>, IQueryHandler<,>, IMessageContext<>, IQueryContext<>
    Routers/      ICommandRouter, IEventRouter, IQueryRouter, IRoute66Router
    Serializer/   IMessageSerializer
    Transport/    ICommandTransport, IEventTransport, IQueryTransport
  Messaging/
    MessageEnvelope.cs          A message ready to send, described by its CloudEvents attributes
    MessageEnvelopeFactory.cs   Builds the envelope: id, source, type, time, correlation and causation
    CloudEventAttributes.cs     CloudEvents attribute names and the AMQP binding's cloudEvents_ prefix
    MessageTypeAttribute.cs     [MessageType("…")], the stable name a message type is sent under
    MessageTypeNames.cs         Resolves that name: the attribute, else prefix + snake_case class name, else the full .NET name
    MessageContext.cs           IMessageContext<T>: the message, its IDs, and routing that continues the conversation
    QueryContext.cs             IQueryContext<T>: the query, its IDs, and further queries
    MessageMetadata.cs          A message's ID, correlation ID and causation ID, and the rules for a new message's
    DeliveryIdentity.cs         Stable keys for the producer, message and receiving application
    MessageScope.cs             The current conversation, flowing with async calls; BeginConversation for entry points
    ScheduledMessage.cs         What scheduling returns: the ID to cancel with, and the delivery time
    AmqpCloudEventReader.cs     Reads a CloudEvent back from AMQP-style properties, with either binding prefix
  Execution/
    DeliveryInfo.cs             Mapped contract, operation, identity and state for one delivery
    HandlerExecution.cs         Typed policy, one-use handler attempt and explicit outcomes
    DeliveryReservation.cs      Detect self-wait across nested dispatches
    OutgoingCaptureScope.cs     Router-specific capture of immediate sends and publishes
  Handling/
    HandlerRunner.cs            Scope, telemetry, invocation and recovery for each attempt
    HandlerGroup.cs             Coordinate the selected policy and ordered duplicate recovery
  Recoverability/
    RecoverabilityOptions.cs    Retry limits, delay settings, exception predicate and exhaustion action
    RecoverabilityPolicy.cs     Validated policy snapshot and capped exponential backoff with jitter
    HandlerRecovery.cs          Failure classification, cancellation-aware waits and retry metrics
  Diagnostics/
    Route66Telemetry.cs         The ActivitySource and Meter names to collect, both "Late4dTrain.Route66"
    Route66Metrics.cs           The instruments, one set per service provider through IMeterFactory
    MessageSendTelemetry.cs     A broker transport's producer span and send metrics
    MessageProcessTelemetry.cs  A receive loop's consumer span, joining the sender's trace, and processing metrics
    MessageHandlingTelemetry.cs The handle span, logging scope, handling logs and route66.handler.duration
  Logging/
    CoreLog.cs                  The core's log events (1000–1999), source-generated with [LoggerMessage]
    MessageLogScope.cs          The logging scope around a message's handlers: MessageType, MessageId, CorrelationId, CausationId
  Receiving/
    BrokerDelivery.cs           Reuse a body read and optional cache lookup across retries
    ReceivedMessageProcessor.cs Turns a received CloudEvent back into a message and runs its handlers, or answers a query
    ReceiveResult.cs            Handled, or rejected with a reason, and a query's answer
    ReceivableMessages.cs       What a broker can deliver: commands, events and queries
  Querying/
    PendingQueries.cs           The queries sent over a broker that are waiting for their answers, matched by causation ID
    QueryAnswers.cs             How an answer is typed: the query's type and .answered or .failed
    QueryFailure.cs             A failed answer's data: the error type and message
    Query{Failed,Timeout}Exception.cs   What QueryAsync throws when the answer is a failure, or doesn't come in time
    QueryTypes.cs               Recognises query types at run time, and their result types
  Routing/
    Route66Router.cs          The single router; dispatches each message type to its transport

Late4dTrain.Route66.Serialization.SystemTextJson/
  SystemTextJsonMessageSerializer.cs   Default IMessageSerializer for broker transports

Late4dTrain.Route66.Direct/
  Direct{Command,Query,Event}Transport.cs   Resolve handlers from a new DI scope per dispatch and hand them a context, inside the message's scope
  DirectScheduler.cs                        Holds scheduled messages in memory and dispatches them when they're due

Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/
  Route66ServiceCollectionExtensions.cs   AddRoute66, in code or from configuration; registers the router once
  Route66Builder.cs                       Extended by each transport's Use… method; Add*Route; Source; MessageTypePrefix;
                                          WhenConfigured and GetMessageType for configured routes
  ExecutionPolicyRegistration.cs         Select disjoint policies and register recovery participants
  HandlerStoreOptions.cs                  Store ownership, selection, session registration and initialization
  Route66ConfigurationExtensions.cs       Reading a package's section: unknown and missing settings fail with their path
  Route66RouteRegistry.cs                 Internal; collects routes, the source and the prefix, and builds the router
  Route66ServiceProviderExtensions.cs     GetEnvelopeFactoryFor, which broker transports use to name their message types up front

Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/
  DirectRoute66BuilderExtensions.cs    UseDirect
  Route66DirectOptions.cs             Receive, Send, Publish, Query, ScheduleSend and SchedulePublish

Late4dTrain.Route66.AzureServiceBus/
  ServiceBusEntityCreator.cs          Provision queues, topics and subscriptions
  ServiceBusReceiveLoop.cs            Receive and settle deliveries
  ServiceBusAnswerReceiver.cs         Listen for query replies

Late4dTrain.Route66.RabbitMq/
  RabbitMqEntityCreator.cs            Provision queues, exchanges and bindings
  RabbitMqReceiveLoop.cs              Consume and settle deliveries

Late4dTrain.Route66.{AzureServiceBus,RabbitMq}.Extensions.Microsoft.DependencyInjection/
  Transport registration, configuration, connection caches and hosted services

Late4dTrain.Route66.Core.Tests/
  MessageContextTests.cs
  MessageScopeTests.cs
  MessageEnvelopeFactoryTests.cs
  MessageTypeNamesTests.cs
  PendingQueriesTests.cs
  QueryAnsweringTests.cs
  Route66EnvelopeSettingsTests.cs
  Fixtures/

Late4dTrain.Route66.Direct.Tests/
  DirectCommandRegistrationTests.cs
  DirectEventRegistrationTests.cs
  DirectMessageContextTests.cs
  DirectQueryRegistrationTests.cs
  DirectSchedulingTests.cs
  Fixtures/
    DirectCommandRegistrationFixture.cs
    DirectEventRegistrationFixture.cs
    DirectMessageContextFixture.cs
    DirectQueryRegistrationFixture.cs
    DirectSchedulingFixture.cs

Late4dTrain.Route66.Inbox/
  HandlerInbox.cs                    Execution policy and scoped session
  IInboxStore.cs                     Receipt, lookup, transaction and session contracts
  InboxMaintenance.cs                Initialization and bounded cleanup
Late4dTrain.Route66.Inbox.Extensions.Microsoft.DependencyInjection/
  InboxRoute66BuilderExtensions.cs   UseInbox and scoped session registration
  InboxCleanupService.cs             Hosted maintenance
Late4dTrain.Route66.Inbox.{SqlServer,PostgreSql,MongoDb}/
  Provider store, options and Use…Store extension

Late4dTrain.Route66.Outbox/
  HandlerOutbox.cs                   Transaction boundary and receipt handling
  ProducerOutbox.cs                  Explicit operations, duplicate checks and staging
  IProducerOutbox.cs                 Writer, schedule handles and transaction APIs
  IProducerOutboxStore.cs            Optional store capabilities and scheduled children
  IOutboxStore.cs                    Receipt, lease, transaction and session contracts
  IOutboxRecoveryStore.cs            Optional atomic failure and resume operations
  OutboxRecovery.cs                  Paged quarantine, inspection and conditional resume
  OutgoingBatch.cs                   Snapshots of outgoing commands and events
  OutboxDispatcher.cs                Leases, ordered delivery and progress
Late4dTrain.Route66.Outbox.Extensions.Microsoft.DependencyInjection/
  OutboxRoute66BuilderExtensions.cs  UseOutbox and scoped session registration
  OutboxWorker.cs                    Hosted recovery and receipt cleanup
Late4dTrain.Route66.Outbox.{SqlServer,PostgreSql,MongoDb}/
  Provider store, options and Use…Store extension
Late4dTrain.Route66.Recovery/
  RecoveryDispatcher.cs             Broker handoff, quarantine, inspection and conditional resume
  RecoveryDrain.cs                  Fenced claims, lease renewal, replay and retention
  IRecoveryStore.cs                 Storage contract for atomic transitions and metadata scans
Late4dTrain.Route66.Recovery.Extensions.Microsoft.DependencyInjection/
  RecoveryRoute66BuilderExtensions.cs    Registration and hosted worker
Late4dTrain.Route66.Recovery.{PostgreSql,SqlServer,MongoDb}/    Durable stores and registration
Late4dTrain.Route66.Outbox.EntityFrameworkCore/
  EntityFrameworkOutboxExtensions.cs  Stage on the context's current transaction

Shared/Relational/                   Linked ADO.NET helpers used by the SQL providers

Late4dTrain.Route66.Sagas/
  ISagaHandler.cs and lifecycle interfaces   A saga's steps and their roles
  ISagaContext.cs                    The message context and conditional outcomes
  ISagaStateStore.cs                 The store contract: conditional inserts, updates and deletes
  InMemorySagaStateStore.cs          The store for tests and local development
  SagaRunner.cs                      Finds, runs and saves a step, retrying on conflicts and sending held messages after saving
  SagaMessageHandlers.cs             Independent command and event adapters
  SagaMessageRecovery.cs             Retry pending sends using delivery identity alone

Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/
  SagaRoute66BuilderExtensions.cs    UseSagas
  Route66SagaOptions.cs              The store, and Add<TSaga, TState>
  SagaRegistration.cs                StartsWith, ContinuesWith, EndsWith, CancelsWith, Named

Late4dTrain.Route66.Sagas.{SqlServer,PostgreSql,MongoDb,AzureTableStorage}/
  *SagaStateStore.cs                 The store, with its table script or table creation
  *SagaStoreOptions.cs               Connection string and table or collection names
  *SagaStoreExtensions.cs            Use…Store on Route66SagaOptions

```

Outside `src`:

```
.github/scripts/release.py                          Checks the graph, plans a release and verifies packages
.github/scripts/release_gate.py                     Checks merged PR and Component tests evidence before release
.github/scripts/smoke_packages.py                   Builds a local prerelease and isolated consumers
.github/scripts/verify_azure_test_results.py        Verifies enabled integration suites in TRX files
.github/scripts/container_tests.py                  Disposable full-suite and Azure SQL container runs
.github/workflows/component-tests.yml     Component, package and container checks for PRs and main
.github/workflows/terraform-azure-plan.yml   Offline Terraform validation for PRs
.github/workflows/terraform-azure-destroy.yml   Manual and scheduled recovery of recorded deployments
.github/workflows/integration-tests.yml   Manual rehearsals and required live tests for every release tag
.github/workflows/azure-terraform.yml     Trusted temporary infrastructure lifecycle
.github/workflows/release.yml             Publishes all packages at one version from a v<version> tag
deploy/azure/terraform/                   The Azure resources the integration tests use
demo/                                     Runnable demos, one for each transport and one mixing them; see demo/README.md
```
