# Managing quarantined deliveries

Install this bridge alongside the [recovery dispatcher](../Late4dTrain.Route66.Recovery/README.md), the selected recovery store and the transport. Use a single `Route66Management` per application. Only explicitly bound endpoints appear in the facade. The core operations package and health checks can run independently.

## Bind an endpoint

The application already has an `order-board` receiver with `DurableRetry("order-board", ...)`. The owner label `orders` identifies the application that owns the dispatcher. Use the same labels in the monitor. Supply an authenticated principal from the host. The example assumes a trusted issuer grants permissions and a stable, non-sensitive operator ID. Validate the principal and issuer before passing claims to the facade.

```csharp
using System.Security.Claims;
using Late4dTrain.Route66.Operations;
using Late4dTrain.Route66.Operations.Recovery;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recovery;
using Microsoft.Extensions.DependencyInjection;

static ValueTask<string?> Authorize(ClaimsPrincipal user, string owner,
    string endpoint, ManagementPermission action, CancellationToken token)
{
    token.ThrowIfCancellationRequested();
    string? actor = user.HasClaim("route66-grant", $"{owner}/{endpoint}/{action}")
        ? user.FindFirst("operator-id")?.Value : null;
    return ValueTask.FromResult(actor);
}

services.AddSingleton(sp =>
{
    var dispatcher = sp.GetRequiredService<RecoveryDispatcher>();
    var board = new RecoveryManagementEndpoint("orders", "order-board",
        dispatcher, observationAlias: "board");
    return new Route66Management(new[] { board }, Authorize,
        sp.GetService<IOperationsMonitor>());
});
```

This registration allows inspection only. The host controls the stable owner label, endpoint IDs and source aliases. Use 1–128 ASCII letters, digits, dots, hyphens and underscores. The labels `.` and `..` are reserved. The dispatcher determines the actual owner from the application source, which must remain stable across deployments. The facade reads cached status only when the monitor's owner and receiver match. An absent observation gives `Unknown`. Use `new ObservedEndpoint("orders", "notifications", "notifier")` alongside the board to offer status alone for a second receiver with observation alias `notifier`.

Grant `Inspect`, `Resume` and `Import` independently per owner and endpoint. Return null to deny, including for unknown scopes. Authorisation runs before lookup, including on a resume after preview. Keep grants and actor IDs independent of request bodies. The default limit is eight concurrent calls and a 15-second timeout, configurable up to 64 and two minutes. On timeout, cancellation runs separately from the response. An operation still unwinding or running a cancellation callback occupies a slot until both finish.

## Inspect and resume one record

1. Use `StatusAsync` to check receiver health. Call `ListFailedAsync` with a limit of 1–100. Pass the opaque `Next` as the exclusive `after` cursor until null, even on an empty page. Each request seeks a single owner and endpoint in the quarantine index. A changed row can be skipped after the index read. Use the [same cursor key](../Late4dTrain.Route66.Recovery/README.md#inspect-a-single-endpoint) across replicas. A record ID, a modified cursor or a cursor from another scope is invalid. Custom stores without `IRecoveryEndpointQuery` report unavailable for this operation.
2. Read `PreviewAsync` using the returned `RecordId`. This opaque identifier includes the original endpoint identity. The response omits payload data, contract names, headers, unrecognised reason text and the audit trail. A failed or blocked preview never authorises a change.
3. Reconcile earlier effects, repair the underlying problem and check that the original binding and consumer are still valid. Enable `allowResume: true` on the facade and grant `Resume` only to approved operators.

```csharp
var management = provider.GetRequiredService<Route66Management>();
var item = await management.PreviewAsync(user, "orders", "order-board", recordId, token);
if (item.CanResume)
{
    var accepted = await management.ResumeAsync(user, "orders", "order-board",
        item.RecordId, item.Revision, operationId, "Projection database restored", token);
    var current = await management.PreviewAsync(user, "orders", "order-board",
        accepted.RecordId, token);
}
```

4. Supply one stable operation ID for this record and decision. The reason must be 1–256 printable characters and must exclude sensitive data. The dispatcher atomically stores the operator, decision, revision and audit history with the transition to pending. If the acknowledgement is lost, the bridge checks the authoritative record for a matching operation. After a timeout or disconnect, retry with the same actor, operation ID, original revision and reason. A conflicting decision fails. Do not switch to a fresh operation ID to resolve uncertainty.
5. Check `PreviewAsync` for pending, leased, completed or renewed quarantine and verify the protected application effect. The worker retries the original identity on the original endpoint. A completed marker and audit expire together after the configured recovery retention period. Retain a separate controlled audit export if investigations need a longer history. Outgoing [outbox](../Late4dTrain.Route66.Outbox/README.md#quarantine-and-resume) and [saga](../Late4dTrain.Route66.Sagas/README.md#quarantine-and-resume) repairs use their own feature-owned APIs.

## Import native dead letters

Configure one [Service Bus](../Late4dTrain.Route66.AzureServiceBus/README.md#durable-retry-and-dead-letter-import) or [RabbitMQ](../Late4dTrain.Route66.RabbitMq/README.md#durable-retry-and-dead-letter-import) importer for the original source. Replace the board binding in the example and enable `allowImport: true` on the facade.

```csharp
var importer = sp.GetServices<IDeadLetterImporter>().Single(i => i.EndpointId == "order-board");
var board = new RecoveryManagementEndpoint("orders", "order-board", dispatcher,
    observationAlias: "board", importSource: "board-dead", importer: importer);
```

Call `ImportAsync(user, "orders", "order-board", "board-dead", maximum: 10, token: token)`. A call processes up to 100 items. The mapping fixes the native source and endpoint, and the bridge checks the importer's dispatcher. The broker acknowledges only a confirmed handoff. After interruption check the quarantine and repeat a bounded import from the same source. Duplicate evidence retains one record. Imported items require separate review and explicit resume.

The [ASP.NET Core adapter](../Late4dTrain.Route66.Operations.AspNetCore/README.md) exposes an optional HTTP surface over this facade.
