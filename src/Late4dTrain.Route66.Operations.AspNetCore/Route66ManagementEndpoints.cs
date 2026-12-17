using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Late4dTrain.Route66.Operations;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.AspNetCore.Builder;

/// <summary>Map a policy-protected, read-only management group. Enable each mutation separately.</summary>
public static class Route66ManagementEndpoints
{
    private const int MaxRequestBytes = 4096;
    private static readonly JsonSerializerOptions Input = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = 3,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static RouteGroupBuilder MapRoute66Management(this IEndpointRouteBuilder routes, string authorizationPolicy,
        string prefix = "/route66", bool allowResume = false, bool allowImport = false,
        int maxConcurrent = 8, TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizationPolicy);
        var management = routes.ServiceProvider.GetRequiredService<Route66Management>();
        if (maxConcurrent is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(maxConcurrent));
        var slots = new SemaphoreSlim(maxConcurrent, maxConcurrent);
        var duration = timeout ?? TimeSpan.FromSeconds(15);
        if (duration < TimeSpan.FromMilliseconds(1) || duration > TimeSpan.FromMinutes(2))
            throw new ArgumentOutOfRangeException(nameof(timeout));

        var group = routes.MapGroup(prefix.TrimEnd('/') + "/{owner}/{endpoint}");
        group.RequireAuthorization(authorizationPolicy).RequireAuthorization(policy => policy.RequireAuthenticatedUser());
        group.MapGet("/", (HttpContext http, string owner, string endpoint) =>
            ServeAsync(http, async token => Results.Ok(await management.StatusAsync(http.User, owner, endpoint, token))));
        group.MapGet("/failed", (HttpContext http, string owner, string endpoint) =>
            ServeAsync(http, async token =>
            {
                var query = http.Request.Query;
                var limit = 25;
                if (query.Any(item => item.Key is not ("after" or "limit") || item.Value.Count != 1) ||
                    query.TryGetValue("limit", out var value) && !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out limit))
                    return Results.BadRequest();
                return Results.Ok(await management.ListFailedAsync(http.User, owner, endpoint, query["after"].FirstOrDefault(), limit, token));
            }));
        group.MapGet("/work/{recordId}", (HttpContext http, string owner, string endpoint, string recordId) =>
            ServeAsync(http, async token => Results.Ok(await management.PreviewAsync(http.User, owner, endpoint, recordId, token))));

        if (allowResume)
            group.MapPost("/work/{recordId}/resume", (HttpContext http, string owner, string endpoint, string recordId) =>
                ServeAsync(http, async token =>
                {
                    var body = await ReadAsync<ResumeRequest>(http.Request, token);
                    var accepted = await management.ResumeAsync(http.User, owner, endpoint, recordId,
                        body.Revision, body.OperationId, body.Reason, token);
                    var path = http.Request.PathBase.Add(http.Request.Path).ToUriComponent().TrimEnd('/');
                    return Results.Accepted(path[..path.LastIndexOf('/')], accepted);
                }));
        if (allowImport)
            group.MapPost("/imports/{source}", (HttpContext http, string owner, string endpoint, string source) =>
                ServeAsync(http, async token =>
                {
                    var body = await ReadAsync<ImportRequest>(http.Request, token);
                    var imported = await management.ImportAsync(http.User, owner, endpoint, source, body.Maximum, token);
                    return Results.Ok(new { imported });
                }));
        return group;

        // Also bound the HTTP body read. The facade has a separate bound for work still
        // unwinding after a request expires or its client disconnects.
        async Task<IResult> ServeAsync(HttpContext http, Func<CancellationToken, Task<IResult>> process)
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!slots.Wait(0)) return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            deadline.CancelAfter(duration);
            var operation = ProcessAndReleaseAsync(deadline.Token);
            try
            {
                return await operation.WaitAsync(deadline.Token);
            }
            catch (ManagementException failure)
            {
                return Results.StatusCode(failure.Failure switch
                {
                    ManagementFailure.InvalidRequest => StatusCodes.Status400BadRequest,
                    ManagementFailure.NotFound => StatusCodes.Status404NotFound,
                    ManagementFailure.Conflict => StatusCodes.Status409Conflict,
                    ManagementFailure.Busy => StatusCodes.Status429TooManyRequests,
                    ManagementFailure.TimedOut => StatusCodes.Status504GatewayTimeout,
                    _ => StatusCodes.Status503ServiceUnavailable
                });
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                _ = operation.ContinueWith(static finished => { _ = finished.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
            }
            catch (Exception error) when (error is JsonException or BadHttpRequestException or IOException)
            {
                return Results.BadRequest();
            }

            async Task<IResult> ProcessAndReleaseAsync(CancellationToken token)
            {
                try
                {
                    return await process(token);
                }
                finally
                {
                    slots.Release();
                }
            }
        }
    }

    private static async Task<T> ReadAsync<T>(HttpRequest request, CancellationToken token) where T : class
    {
        if (!request.HasJsonContentType() || request.Query.Count != 0 || request.ContentLength > MaxRequestBytes)
            throw new ManagementException(ManagementFailure.InvalidRequest);
        var bytes = new byte[MaxRequestBytes + 1];
        var count = 0;
        while (count < bytes.Length)
        {
            var read = await request.Body.ReadAsync(bytes.AsMemory(count), token);
            token.ThrowIfCancellationRequested();
            if (read == 0) break;
            count += read;
        }
        if (count > MaxRequestBytes) throw new ManagementException(ManagementFailure.InvalidRequest);
        return JsonSerializer.Deserialize<T>(bytes.AsSpan(0, count), Input)
            ?? throw new ManagementException(ManagementFailure.InvalidRequest);
    }

    private sealed record ResumeRequest(string Revision, string OperationId, string Reason);
    private sealed record ImportRequest(int Maximum);
}
