# Package segregation review before Phase 9B

**18 December 2026 · Baseline [main at 4035829](https://github.com/late4dtrain/route66/commit/40358299e7464b9cd9ca18ab6273ed2e14c17281)**

The 35 packages remain independently selectable within the [documented dependency rules](../../README.md#project-separation). All 60 direct Route66 references match the intended graph. The 25 release components are acyclic. No public API, target framework, package version policy or dependency change was needed.

## What changed

| Finding | Action and verification |
|---|---|
| Eleven packages only appeared in broader consumer builds. A misplaced reference could become part of the expected graph because the old check followed the project files. | The [architecture tests](../../.github/scripts/tests/test_architecture.py) now specify the direct references and component for every package independently. [Smoke tests](../../.github/scripts/smoke_packages.py) build a consumer for every package in isolation, plus the combined cases. A separate test proves that renaming a consumer cannot hide an unexpected hosting dependency. |
| Four SQL receipt providers repeated the same binding, factory selection and conflict checks. | [ReceiptRegistration](../../src/Shared/Relational/ReceiptRegistration.cs) compiles into those four packages using their existing linked source. Each provider retains its dialect, settings and store construction. All 28 [registration cases](../../src/Late4dTrain.Route66.Inbox.Tests/RelationalRegistrationTests.cs) passed before and after extraction. |
| The Operations bridge duplicated Recovery’s private key format. | [Recovery](../../src/Late4dTrain.Route66.Recovery/RecoveryManagement.cs) validates the key before touching a store. The [bridge](../../src/Late4dTrain.Route66.Operations.Recovery/RecoveryManagementEndpoint.cs) still checks endpoint ownership and maps failures. All 99 Operations component cases passed before and after removal, including three new malformed-key cases. |
| Cleanup settings used a broker capacity helper for generic binding. | Both callers now use the same internal reader in [shared configuration](../../src/Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/Route66ConfigurationExtensions.cs). Each caller keeps its own validation and defaults. |

## Behaviour and ownership

- [Core dispatch](../../src/Late4dTrain.Route66.Core/Handling/HandlerGroup.cs) uses execution policy, duplicate recovery and outgoing capture contracts. [Independent-handler tests](../../src/Late4dTrain.Route66.Inbox.Tests/IndependentHandlerReceiptTests.cs) and [Outbox selection tests](../../src/Late4dTrain.Route66.Outbox.Tests/OutboxSelectionTests.cs) exercise dispatch without unnecessary store access. No dispatch order, transaction or settlement path changed.
- Shared DI resolves configured message names and registered handlers. The transports own broker clients, entity management, dead-letter import and settlement. Direct works without either broker or any persistence feature.
- Feature runtimes reference Core. Their DI packages own registration and hosted work. Each provider brings its own driver. EF Core Relational and the ASP.NET Core framework are confined to their adapters. The Operations–Recovery bridge is an explicit dependency for applications that choose repair operations.
- The SQL helper creates no new assembly or friend access. Changes to its linked file are release inputs for both relational Inbox and both relational Outbox packages. Sagas and Recovery do not compile it.

## Package-by-package evidence

The table uses the packed NuGet manifests and the restored consumer assets. Names omit `Late4dTrain.Route66.`. DI means `Extensions.Microsoft.DependencyInjection`, and ME means `Microsoft.Extensions`. The fourth column counts all other Route66 packages restored for the single selected package, including transitive dependencies. The last column lists direct external dependencies only.

| Package | Release component | Direct Route66 dependencies | Other Route66 packages installed | External dependencies |
|---|---|---|---:|---|
| AzureServiceBus | servicebus | Core, Serialization.SystemTextJson | 2 | Azure.Messaging.ServiceBus, ME.Logging.Abstractions |
| AzureServiceBus.DI | servicebus | AzureServiceBus, Core, DI | 4 | ME.DependencyInjection.Abstractions, ME.Hosting.Abstractions |
| Core | core | — | 0 | ME.DependencyInjection.Abstractions, ME.Diagnostics.Abstractions, ME.Logging.Abstractions, Microsoft.Bcl.TimeProvider, System.Diagnostics.DiagnosticSource |
| DI | core | Core | 1 | ME.Caching.Abstractions, ME.Configuration.Abstractions, ME.Configuration.Binder, ME.DependencyInjection.Abstractions |
| Direct | direct | Core | 1 | ME.Logging.Abstractions |
| Direct.DI | direct | Core, DI, Direct | 3 | ME.DependencyInjection.Abstractions |
| Inbox | inbox | Core | 1 | — |
| Inbox.DI | inbox | DI, Inbox | 3 | ME.Hosting.Abstractions |
| Inbox.MongoDb | inbox-mongodb | Inbox, Inbox.DI | 4 | MongoDB.Driver |
| Inbox.PostgreSql | inbox-postgresql | Inbox, Inbox.DI | 4 | Npgsql |
| Inbox.SqlServer | inbox-sqlserver | Inbox, Inbox.DI | 4 | Microsoft.Data.SqlClient |
| Operations | operations | Core | 1 | — |
| Operations.AspNetCore | operations-aspnetcore | Operations | 2 | Microsoft.AspNetCore.App (framework) |
| Operations.DI | operations | Operations | 2 | ME.Diagnostics, ME.Diagnostics.HealthChecks, ME.Hosting.Abstractions, ME.Logging |
| Operations.Recovery | operations-recovery | Operations, Recovery | 3 | — |
| Outbox | outbox | Core | 1 | System.Text.Json |
| Outbox.DI | outbox | DI, Outbox | 3 | ME.Hosting.Abstractions |
| Outbox.EntityFrameworkCore | outbox-efcore | Outbox | 2 | Microsoft.EntityFrameworkCore.Relational |
| Outbox.MongoDb | outbox-mongodb | Outbox, Outbox.DI | 4 | MongoDB.Driver |
| Outbox.PostgreSql | outbox-postgresql | Outbox, Outbox.DI | 4 | Npgsql |
| Outbox.SqlServer | outbox-sqlserver | Outbox, Outbox.DI | 4 | Microsoft.Data.SqlClient |
| RabbitMq | rabbitmq | Core, Serialization.SystemTextJson | 2 | ME.Logging.Abstractions, RabbitMQ.Client |
| RabbitMq.DI | rabbitmq | Core, DI, RabbitMq | 4 | ME.DependencyInjection.Abstractions, ME.Hosting.Abstractions |
| Recovery | recovery | Core | 1 | System.Text.Json |
| Recovery.DI | recovery | DI, Recovery | 3 | ME.Hosting.Abstractions |
| Recovery.MongoDb | recovery-mongodb | Recovery, Recovery.DI | 4 | MongoDB.Driver |
| Recovery.PostgreSql | recovery-postgresql | Recovery, Recovery.DI | 4 | Npgsql |
| Recovery.SqlServer | recovery-sqlserver | Recovery, Recovery.DI | 4 | Microsoft.Data.SqlClient |
| Sagas | sagas | Core | 1 | ME.Logging.Abstractions, System.Text.Json |
| Sagas.AzureTableStorage | sagas-azuretables | Sagas, Sagas.DI | 4 | Azure.Data.Tables, System.Text.Json |
| Sagas.DI | sagas | DI, Sagas | 3 | ME.DependencyInjection.Abstractions, ME.Hosting.Abstractions |
| Sagas.MongoDb | sagas-mongodb | Sagas, Sagas.DI | 4 | MongoDB.Driver |
| Sagas.PostgreSql | sagas-postgresql | Sagas, Sagas.DI | 4 | Npgsql |
| Sagas.SqlServer | sagas-sqlserver | Sagas, Sagas.DI | 4 | Microsoft.Data.SqlClient |
| Serialization.SystemTextJson | core | Core | 1 | System.Text.Json |

## Follow-up review on 22 December 2026

- The original factory precedence test also passed if registration ignored the factory. The revised test supplies an invalid configuration value and proves that the explicit factory is called once on first use and its connection is disposed. This covers both features and both SQL providers.
- A consumer can supply a missing hosting assembly. The smoke test now checks the packed manifest directly. Only the seven hosted registration packages declare `Microsoft.Extensions.Hosting.Abstractions`. No package declares a full host.
- The first Linux CI run timed out while waiting for a simulated saga store to start. The [paging tests](../../src/Late4dTrain.Route66.Sagas.Tests/SagaPagingTests.cs) now wait for the store to enter the read before triggering cancellation or advancing the clock. The reader must time out while the store is still blocked. A test watchdog can no longer satisfy the timeout assertion.

These follow-up changes affect tests and verification tooling only. Production deadlines and package dependencies are unchanged.

## Verification

| Check | Result |
|---|---|
| Release build and formatting | Passed. The formatter reported the existing workspace loading warning. |
| Characterisation | All 1,874 original component test IDs and their execution counts were retained. Eight registration and three management cases brought the total to 1,885. |
| Full local Release suite | 2,243 passed, including 358 integration cases across local services. All 11 assemblies and 188 required checks passed with no skips. |
| Local services | RabbitMQ, SQL Server, PostgreSQL, MongoDB, Azurite and the loopback Service Bus simulator. Five disposable service containers were removed. |
| Release and architecture tooling | 120 Python tests passed. |
| Consumer builds | 45 passed, up from 34. Direct dispatch and Table Storage JSON runtime checks also passed. |
| Package compatibility | The .NET SDK’s strict ApiCompat comparison passed for all 35 baseline and candidate package pairs. NuGet dependency groups, versions and target frameworks matched. |
| Dependency audit | 103 targets covered, zero findings. |

Use the [component and package commands](../../README.md#verifying-packages-locally) and the [local service instructions](../../README.md#running-the-tests) to repeat the checks. This review leaves the [Phase 9A capacity limits and Phase 9B live Azure work](../production-readiness-09-production-certification.md#9a-local-decision--18-december-2026) open.
