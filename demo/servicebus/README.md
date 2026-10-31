# Azure Service Bus demo

Two applications talking over Service Bus:
- **Route66.Demo.ServiceBus.Api** takes orders over HTTP, sends them to the kitchen, and keeps a board of dinners.
- **Route66.Demo.ServiceBus.Kitchen** handles the orders, and publishes when each dinner is ready.

They share their messages through **Route66.Demo.ServiceBus.Contracts**. Both set Route66 up with the fluent API, and each also has the same setup in its `appsettings.json`, as a working example of [configuration](#two-ways-to-set-it-up).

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
    par API subscription
        SB-->>API: DinnerIsReady from dinner-events
        API->>Board: Mark dinner ready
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

`DinnerIsReady` is published once to the `dinner-events` topic. The API and kitchen are separate projects, each with its own subscription (`api` and `kitchen`), so both receive a copy. If either service runs several pods, those pods share their service's subscription and split its messages.

## What you need

A Service Bus namespace, Standard tier or above (topics need it), and a connection string with Manage, Send and Listen. `EnsureCreated` uses Manage to create the queues, topic and subscriptions. Either:
- **Use this repository's Terraform:** it creates a namespace and a suitable connection string. See [deploy/azure/terraform](../../deploy/azure/terraform/README.md).

  ```sh
  cd deploy/azure/terraform && terraform init && terraform apply
  export ConnectionStrings__ServiceBus="$(terraform output -raw servicebus_connection_string)"
  ```
- **Use a namespace of your own:** take a shared access policy's connection string, without `EntityPath`, from the Azure portal.

Both applications read the connection string from `ConnectionStrings:ServiceBus`. The simplest way to give it to both is the environment variable above, set in each terminal; it stays out of source control that way. Without it, they stop at startup, saying what to set.

## Running it

In one terminal, the kitchen:

```sh
export ConnectionStrings__ServiceBus="Endpoint=sb://…"
dotnet run --project demo/servicebus/Route66.Demo.ServiceBus.Kitchen
```

In another, the API, on `http://localhost:5067`:

```sh
export ConnectionStrings__ServiceBus="Endpoint=sb://…"
dotnet run --project demo/servicebus/Route66.Demo.ServiceBus.Api
```

The first start creates:
- the queues `order-dinner` and `chase-dinner`;
- the topic `dinner-events`;
- its subscriptions `api` and `kitchen`, each with a rule that selects `DinnerIsReady`.

Later starts find them there.

## Trying it

The requests are also in [Route66.Demo.ServiceBus.Api.http](Route66.Demo.ServiceBus.Api/Route66.Demo.ServiceBus.Api.http).

```sh
curl -i -X POST localhost:5067/dinners -H 'Content-Type: application/json' -H 'X-Correlation-Id: table-12' \
     -d '{"dish":"Risotto","guests":2}'                          # note the dinnerId
curl localhost:5067/dinners/<dinnerId>                           # "ordered", then "ready" about five seconds later
curl -X POST 'localhost:5067/dinners/<dinnerId>/chase?inSeconds=30' -H 'X-Correlation-Id: table-12'   # note the scheduledMessageId
curl -i -X DELETE localhost:5067/dinners/chases/<scheduledMessageId>                                   # 204: withdrawn
```

**What the logs show:**
- **The kitchen** cooks the dinner, then clears its station when its own subscription gets `DinnerIsReady`.
- **The API** gets its copy of the same event and marks the dinner ready.
- **Both** log `CorrelationId:table-12`, the conversation the order began.
- **An uncancelled chase** reaches the kitchen when it's due.

| Endpoint | Message | Service Bus |
|---|---|---|
| `POST /dinners` | `OrderDinner`, a command | Sent to the `order-dinner` queue |
| `GET /dinners/{id}` | `GetDinner`, a query | None: the API answers it directly. Queries can go over a broker too; the [mixed demo](../mixed/README.md) sends some. |
| `POST /dinners/{id}/chase?inSeconds=30` | `ChaseDinner`, scheduled | Service Bus holds it and enqueues it when it's due; the ID is its sequence number |
| `DELETE /dinners/chases/{scheduledMessageId}` | | Service Bus withdraws it, until it has been enqueued |

## Two ways to set it up

Each application's [Route66Setup.cs](Route66.Demo.ServiceBus.Api/Route66Setup.cs) sets Route66 up twice, to the same effect.

**In code, with the fluent API.** This is the default: `AddRoute66InCode` routes each message type with `Send<T>().To(…)`, `Publish<T>().To(…)` and `Receive<T>().From(…)`, then calls `EnsureCreated()`. The kitchen also calls `RememberHandledMessages`, so a redelivered order it has already cooked is completed without cooking it again; the cache is in-memory here, which suits one instance.

**From `appsettings.json`.** `AddRoute66FromAppSettings` reads the same setup from the `Route66` section of `appsettings.json`; see [Configuration](../../README.md#configuration-appsettingsjson-and-environment-variables).
- **The routes:** they name each message by its CloudEvents type, such as `com.late4dtrain.dinners.order_dinner`, formed from the `MessageTypePrefix` and the class name.
- **The API's message types:** the API only sends `OrderDinner` and `ChaseDinner` and handles neither, so its `MessageTypeAssemblies` lists the contracts assembly, where they're found.
- **Duplicate skipping:** the kitchen sets `RememberHandledMessagesFor`.
- **EnsureCreated:** the appsettings setup enables it in `appsettings.Development.json`; the fluent setup calls it directly. Elsewhere, entities would come from infrastructure code.
- **The connection string:** it belongs in that section too, as `Route66:AzureServiceBus:ConnectionString`.

To run with it, use the `appsettings` launch profile:

```sh
export Route66__AzureServiceBus__ConnectionString="Endpoint=sb://…"
dotnet run --project demo/servicebus/Route66.Demo.ServiceBus.Kitchen --launch-profile appsettings
dotnet run --project demo/servicebus/Route66.Demo.ServiceBus.Api --launch-profile appsettings
```

## Afterwards

`EnsureCreated` never deletes anything. Delete the queues and topic in the Azure portal, or destroy the whole namespace with `terraform destroy` if you created it with the Terraform. A Standard namespace has an hourly base charge while it exists.
