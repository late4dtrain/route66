# Azure Service Bus demo

The [API](Route66.Demo.ServiceBus.Api/README.md) takes orders over HTTP, sends them to the [kitchen](Route66.Demo.ServiceBus.Kitchen/README.md) and keeps a board of dinners. The kitchen publishes an event when each dinner is ready.

They share a [contracts library](Route66.Demo.ServiceBus.Contracts/README.md). Both default to the fluent API and also have an [appsettings launch profile](#two-ways-to-set-it-up).

```mermaid
sequenceDiagram
    actor Guest
    participant API
    participant SB as Azure Service Bus
    participant Kitchen
    participant Board as API dinner board

    Guest->>API: POST /dinners
    API->>SB: Send OrderDinner
    SB->>Kitchen: Deliver OrderDinner from order-dinner
    Kitchen->>SB: Schedule DinnerIsReady (5 s)
    Note over SB: Publish when the scheduled delivery is due
    par API board subscription
        SB-->>API: DinnerIsReady from api
        API->>Board: Mark dinner ready
    and API notification subscription
        SB-->>API: DinnerIsReady from api-notifications
        API->>API: Record notification
    and Kitchen subscription
        SB-->>Kitchen: DinnerIsReady from dinner-events
        Kitchen->>Kitchen: Clear station
    end

    opt Chase scheduled
        Guest->>API: POST /dinners/{id}/chase?inSeconds=30
        API->>SB: Schedule ChaseDinner in chase-dinner
        alt Cancelled before delivery
            Guest->>API: DELETE /dinners/chases/{scheduledMessageId}
            API->>SB: Cancel scheduled ChaseDinner
        else Chase is due
            SB->>Kitchen: Deliver ChaseDinner
        end
    end
```

`DinnerIsReady` is published once to the `dinner-events` topic. The API's `order-board` and `notifications` endpoints have separate subscriptions. The kitchen retains its own subscription. [Simulate a board outage](../README.md#one-event-two-independent-subscribers) to see one subscriber retry independently. The demo's receipts and recovery records are volatile.

## What you need

Use the .NET 10 SDK and a dedicated Service Bus namespace that supports topics (Standard or Premium). Both processes need a namespace-level policy with Manage, Send and Listen because `EnsureCreated` creates missing entities at startup. Use one of the following methods to supply the connection string in **each** terminal that uses Service Bus. These Bash commands assume the repository root.

### Existing namespace

Use a namespace policy's connection string without `EntityPath`. Enter it at the hidden prompt and press Enter. Keep it out of source files and command history.

```bash
read -rsp 'Service Bus namespace connection string: ' ConnectionStrings__ServiceBus
echo
export ConnectionStrings__ServiceBus
```

### Test namespace from Terraform

Follow the [backend prerequisites](../../deploy/azure/terraform/README.md#state-and-prerequisites) and [local demo instructions](../../deploy/azure/terraform/README.md#local-usage) once. The Terraform example creates a namespace and storage account and can incur Azure charges. Use a dedicated local demo group and state key outside the CI scope.

In each host terminal use the same Azure CLI identity, subscription, checkout and initialized backend as the provisioning terminal. From the repository root, capture the sensitive output without printing it.

```bash
set +x
export ARM_USE_CLI=true ARM_USE_OIDC=false
export ARM_SUBSCRIPTION_ID="$(az account show --query id -o tsv)"
export ARM_TENANT_ID="$(az account show --query tenantId -o tsv)"
ConnectionStrings__ServiceBus=$(terraform -chdir=deploy/azure/terraform output -raw servicebus_connection_string)
export ConnectionStrings__ServiceBus
```

## Running it

Run each command in a separate terminal with the variable set. Start the kitchen first, then the API at `http://localhost:5067`.

```sh
dotnet run --project demo/servicebus/Route66.Demo.ServiceBus.Kitchen
dotnet run --project demo/servicebus/Route66.Demo.ServiceBus.Api
```

Together the hosts create the `order-dinner` and `chase-dinner` queues and the `dinner-events` topic. The API creates the `api` and `api-notifications` subscriptions. The kitchen creates `kitchen`. Each subscribes to `DinnerIsReady`. Check that existing custom subscription rules also allow the required wire names before testing an upgrade.

## Trying it

Open [Route66.Demo.ServiceBus.Api.http](Route66.Demo.ServiceBus.Api/Route66.Demo.ServiceBus.Api.http) or use Bash with `curl` and `jq`. Wait for both processes to start before placing the order.

```bash
api=http://localhost:5067
id=$(curl -fsS "$api/dinners" -H 'Content-Type: application/json' -H 'X-Correlation-Id: table-12' \
    -d '{"dish":"Risotto","guests":2}' | jq -er .dinnerId)
curl -fsS "$api/dinners/$id" | jq
chase=$(curl -fsS -X POST "$api/dinners/$id/chase?inSeconds=30" \
    -H 'X-Correlation-Id: table-12' | jq -er .scheduledMessageId)
curl -i -X DELETE "$api/dinners/chases/$chase"
sleep 6
curl -fsS "$api/dinners/$id" | jq
```

The first GET usually shows `ordered`. The kitchen schedules its ready event five seconds ahead. Allow for broker transit time and repeat the last GET until it shows `ready`. The DELETE returns 204 when Service Bus withdraws the chase, or 409 if the schedule ID is invalid, already cancelled or too late. The dinner proceeds in either case.

Look for `CorrelationId:table-12` in both logs. The kitchen cooks the dinner and clears its station on its own copy of `DinnerIsReady`. The API receives its copy and marks the dinner ready. Skip the DELETE on another run to see the chase reach the kitchen.

| Endpoint | Message | Service Bus |
|---|---|---|
| `POST /dinners` | `OrderDinner`, a command | Sent to the `order-dinner` queue |
| `GET /dinners/{id}` | `GetDinner`, a query | The API answers it directly. See [Mixed](../mixed/README.md) for broker queries. |
| `POST /dinners/{id}/chase?inSeconds=30` | `ChaseDinner`, scheduled | Service Bus holds it until due and returns its sequence number. |
| `DELETE /dinners/chases/{scheduledMessageId}` | Cancel scheduled `ChaseDinner` | The broker can withdraw the chase until it is enqueued. |

## Two ways to set it up

Each application chooses one setup at startup. Compare the [API](Route66.Demo.ServiceBus.Api/Route66Setup.cs) and [kitchen](Route66.Demo.ServiceBus.Kitchen/Route66Setup.cs) implementations.

| Setting | Fluent API (default) | [Configuration](../../README.md#configuration-appsettingsjson-and-environment-variables) |
|---|---|---|
| Broker routes | `AddRoute66InCode` uses `Send<T>().To(…)`, `Publish<T>().To(…)` and `Receive<T>().From(…)`. | `AddRoute66FromAppSettings` reads the `Route66` section and resolves CloudEvents names such as `com.late4dtrain.dinners.order_dinner`. The API's `MessageTypeAssemblies` includes the contracts assembly for outbound commands. |
| Broker handlers | The API binds each `WithHandler` to its `Endpoint` and uses the same name for `DurableRetry`. | The API registers keyed handlers in DI. Each receive entry specifies the matching `Endpoint` and `RecoveryEndpoint`. |
| Event contract and receipts | [DinnerSubscriptions](Route66.Demo.ServiceBus.Api/DinnerSubscriptions.cs) sets aliases, validation, inbox and retry policy. | The API uses the same code for these settings. |
| Kitchen duplicate detection | `RememberHandledMessages` tracks the CloudEvents source and ID together for one hour in memory. | `RememberHandledMessagesFor` sets the same window. |
| Entity creation | Both hosts call `EnsureCreated()`. | Both enable `EnsureCreated` in `appsettings.Development.json`. |
| Direct query | The API configures `GetDinner` with `UseDirect`. | The Direct route and handler stay in code. |

Stop the two default processes. In each terminal, copy the variable from [the setup step](#what-you-need) into the key read by the `appsettings` launch profile, then run the corresponding application.

```bash
export Route66__AzureServiceBus__ConnectionString="$ConnectionStrings__ServiceBus"
```

```sh
dotnet run --project demo/servicebus/Route66.Demo.ServiceBus.Kitchen --launch-profile appsettings
dotnet run --project demo/servicebus/Route66.Demo.ServiceBus.Api --launch-profile appsettings
```

If startup fails, check that the chosen profile has its own key and that both terminals use the same namespace. If the board stays `ordered`, check the kitchen's receipt of `OrderDinner` and the API's subscription on `dinner-events`. Restarting the API clears its in-memory board.

## Afterwards

Stop both hosts and unset the demo variables in each terminal. `EnsureCreated` leaves broker entities in place. Remove only demo resources you created. If you used Terraform, wait until any mixed demo sharing this namespace has stopped. Then follow the [local teardown steps](../../deploy/azure/terraform/README.md#local-usage) to review the exact destroy plan, apply it and confirm cleanup of the demo resources. If that terminal was interrupted, [recover the same target](../../deploy/azure/terraform/README.md#migration-and-interrupted-runs).
