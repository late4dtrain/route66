# Verify required broker destinations

Run [verify_broker_routes.py](verify_broker_routes.py) after provisioning and before enabling publishers. The deployment job issues HTTPS GET requests for the resources named in a reviewed manifest. It never provisions resources, sends messages, edits custom rules or starts consumers. Keep management access in the deployment job. Applications continue to use their ordinary transport credentials.

## Define the required destinations

Copy the [example manifest](fixtures/broker_routes/required.json) to the deployment configuration. Use version 1 and include one or both transport sections. Run separately for each RabbitMQ broker and virtual host or Azure namespace. Keep every field in the chosen section. Use empty arrays for unused collections and an empty object for an unused exchange map.

- **RabbitMQ.** Set `virtualHost` to the decoded virtual host name. List required queues and map each exchange name to its expected type (`direct`, `topic` or `fanout`). List each direct exchange-to-queue binding, including the actual binding pattern in `bindingKey`. Use an empty string for an empty key. An alternate exchange, another subscriber or a different pattern cannot satisfy a missing binding. This checks the declared topology. Verify the publisher's routing key against those patterns in deployment tests.
- **Service Bus.** List queues, topics and subscriptions. Each required entity must be active. In each subscription, `types` lists the exact CloudEvents wire names expected in `cloudEvents_type` correlation filters. Use an empty list only when intentionally checking subscription presence and status alone. Rule names can change. A SQL filter, added constraint or rule action cannot establish an exact match. Additional rules remain untouched. A paginated response fails the check as incomplete.

The check reports missing and unverifiable resources individually. A publisher using [`RequireRoute()`](../src/Late4dTrain.Route66.RabbitMq/README.md#requiring-a-route) can detect a completely unroutable event at runtime. Neither check proves that a consumer is active or that an event has been handled.

Live Service Bus checks verify each ARM resource ID and type, including its Azure subscription, resource group, namespace and parent topic where applicable. Offline snapshots may omit the ARM `id` and `type` fields. If supplied, these must match the resource kind and path from `/namespaces/` onward.

### Version and subject filters

A Service Bus subscription entry can list accepted previous names, required subjects and a session requirement. For example, the following entry requires two correlation filters, each matching a wire name and the subject `table` together.

```json
{
  "topic": "dinner-events",
  "name": "board",
  "types": ["dinner.ready.v2"],
  "aliases": ["dinner.ready.v1"],
  "subjects": ["table"],
  "requiresSession": true
}
```

The verifier checks the full combination of current names, aliases and subjects against `cloudEvents_type` and `cloudEvents_subject`. Omit `subjects` for a type-only rule. Omit `requiresSession` to leave the session setting unchecked. Extra custom rules are left in place, so apply the endpoint predicate as well. For RabbitMQ list every required exchange binding explicitly, including any keys used only by older publishers. The verifier checks the topology while the receiver evaluates event subjects.

## Check live resources

Provide these settings privately in the deployment environment only for the transports in the manifest.

| Transport | Environment settings | Read operations |
| --- | --- | --- |
| RabbitMQ | `ROUTE66_RABBITMQ_MANAGEMENT_HOST` as a DNS name with optional TLS port, `ROUTE66_RABBITMQ_MANAGEMENT_USER`, `ROUTE66_RABBITMQ_MANAGEMENT_PASSWORD` | [RabbitMQ management HTTP API](https://www.rabbitmq.com/docs/http-api-reference) over HTTPS at the default `/api` prefix, reading exchanges, queues and their bindings in the specified virtual host |
| Azure Service Bus | `AZURE_SUBSCRIPTION_ID`, `AZURE_RESOURCE_GROUP`, `ROUTE66_SERVICEBUS_ARM_TOKEN` containing a short-lived Azure Resource Manager access token | Public Azure Resource Manager API version `2024-01-01` for queues, topics, [subscriptions](https://learn.microsoft.com/en-us/rest/api/servicebus/controlplane/subscriptions/get?view=rest-servicebus-controlplane-2024-01-01) and [rules](https://learn.microsoft.com/en-us/rest/api/servicebus/controlplane/rules/list-by-subscriptions?view=rest-servicebus-controlplane-2024-01-01) |

Run from the repository root using the deployment manifest path. Treat every nonzero exit code as a failed deployment check. Exit 1 indicates at least one failed resource check, including unavailable credentials or an unreadable response. Exit 2 indicates a CLI or input error.

```sh
python3 -B build/verify_broker_routes.py required.json --live
```

## Check fixtures offline

The [sample snapshot](fixtures/broker_routes/observed.json) maps URL paths to sanitised GET response bodies. Azure keys start at `/namespaces/` and omit the API version. A snapshot is only evidence about its captured data. Use the live check to gate a deployment. Never commit a credential, broker connection string or raw management export.

```sh
python3 -B build/verify_broker_routes.py build/fixtures/broker_routes/required.json --snapshot build/fixtures/broker_routes/observed.json
python3 -B -m unittest discover -s build -p "test_verify_broker_routes.py"
```
