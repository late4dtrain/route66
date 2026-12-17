# Route66 management on ASP.NET Core

Use this optional .NET 10 package when the host needs HTTP access to a [Route66 management facade](../Late4dTrain.Route66.Operations.Recovery/README.md). The package depends on Operations and the ASP.NET Core shared framework. Install the recovery bridge separately for the built-in broker quarantine. Polling and [health checks](../Late4dTrain.Route66.Operations.Extensions.Microsoft.DependencyInjection/README.md) register no management routes.

## Explicit, read-only mapping

Configure the host's authentication scheme, trusted issuer and a singleton `Route66Management` before building the app. Supply a named host policy. The facade independently checks a principal's exact owner, endpoint and action on every call.

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("operations", policy => policy.RequireClaim("route66-operator", "yes"));
var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapRoute66Management("operations");
```

Keep routes on a restricted host over TLS. For state changes prefer an authenticated service client with a scoped access token. If using ambient browser credentials, enforce the host's anti-forgery policy before accepting writes. Exclude request bodies and sensitive identifiers from access logs.

For a status-only host, supply `new ObservedEndpoint("orders", "order-board", "board")` as a binding in `Route66Management` and pass the host's `IOperationsMonitor`. The monitor must observe endpoint `order-board` under alias `board` for owner `orders`. For an unnamed receiver use the configured alias as both the endpoint and observation alias. A status-only binding serves no failed records or commands. No recovery package is required.

The default prefix is `/route66`. The following paths are relative to `/route66/{owner}/{endpoint}`.

| Method and path | Grant | Response |
| --- | --- | --- |
| `GET /` | Inspect | Cached receiver status, availability, transition time, active callbacks and bounded reason |
| `GET /failed?limit=25&after=...` | Inspect | Quarantined records and the next cursor. Omit `after` for the first page. |
| `GET /work/{recordId}` | Inspect | Redacted preview or status, current revision and eligibility |
| `POST /work/{recordId}/resume` | Resume | 202 with the accepted operation and a `Location` pointing to the status resource |
| `POST /imports/{source}` | Import | Count of confirmed native imports, without replay |

## Enable a specific write

Replace the mapping with `app.MapRoute66Management("operations", allowResume: true)` to expose the resume route. Enable `allowResume` on the facade as well. To permit imports, configure a bound importer and enable `allowImport` in both places. Each route requires its own grant. There is no bulk replay, destination override, payload editing or delete operation.

Use `Content-Type: application/json` for POST requests. The body limit is 4,096 bytes. Extra properties, duplicate keys and query overrides are rejected. Example resume request with the revision returned by preview follows.

```json
{
  "revision": "6b103f3af3224710aabdf8b891a53492",
  "operationId": "incident-42",
  "reason": "Projection database restored"
}
```

An import request takes only `{"maximum":10}`. Page sizes and import counts must be 1–100. The mapping admits eight simultaneous requests and uses a 15-second processing deadline by default. Set `maxConcurrent` and `timeout` for the host. Keep limits on request headers, connections and slow clients in the server or gateway.

A 202 response confirms that the decision was saved. Reconcile the actual delivery separately through the status resource and business data. A 400 indicates invalid input. A 404 hides unknown targets and missing endpoint grants. A 409 requires a new preview or investigation of an operation conflict. A 429 means the concurrency bound was reached. On a 503, 504 or lost response follow the [reconciliation procedure](../Late4dTrain.Route66.Operations.Recovery/README.md#inspect-and-resume-one-record) using the original operation ID. To disable mutations remove the mapping flags and reconcile outstanding accepted operations.
