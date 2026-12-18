using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Operations.Recovery;
using Late4dTrain.Route66.Receiving;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using static Late4dTrain.Route66.Operations.Tests.Management.Incident;

namespace Late4dTrain.Route66.Operations.Tests.Management;

public class HttpTests
{
    private const string Prefix = "/route66/orders/order-board";
    private static ClaimsPrincipal Authorized()
    {
        var user = Caller("authenticated", ManagementPermission.Inspect, ManagementPermission.Resume, ManagementPermission.Import);
        ((ClaimsIdentity)user.Identity!).AddClaim(new Claim("entry", "granted"));
        return user;
    }

    [Theory]
    [InlineAutoData("unmapped", 404)]
    [InlineAutoData("inspect-only", 405)]
    [InlineAutoData("no-policy", 403)]
    [InlineAutoData("anonymous", 401)]
    [InlineAutoData("wrong-scope", 404)]
    [InlineAutoData("wrong-owner", 404)]
    [InlineAutoData("stale", 409)]
    [InlineAutoData("forged", 400)]
    [InlineAutoData("duplicate", 400)]
    [InlineAutoData("oversized", 400)]
    [InlineAutoData("empty", 400)]
    [InlineAutoData("bad-limit", 400)]
    public async Task HostAndEndpointPoliciesProtectTheSingleItemCommand(string mode, int expected, Guid id)
    {
        await using var incident = new Incident(id);
        await incident.GivenOnlyTheBoardFailed();
        await using var host = new Host(incident.Management, map: mode != "unmapped", writes: mode != "inspect-only");
        var user = mode switch
        {
            "anonymous" => new ClaimsPrincipal(),
            "no-policy" => Operator,
            "wrong-scope" => new ClaimsPrincipal(new ClaimsIdentity([new Claim("entry", "granted")], "incident")),
            _ => Authorized()
        };
        var prefix = mode == "wrong-owner" ? "/route66/elsewhere/order-board" : Prefix;
        var path = $"{prefix}/work/{incident.Item.RecordId}/resume";
        string? body = Request(incident.Item, revision: mode == "stale" ? "stale" : null);
        switch (mode)
        {
            case "inspect-only": path = $"{prefix}/work/{incident.Item.RecordId}"; break;
            case "forged": body = body[..^1] + ",\"destination\":\"untrusted\"}"; break;
            case "duplicate": body = body[..^1] + ",\"operationId\":\"forged\"}"; break;
            case "oversized": body += new string(' ', 4096); break;
            case "empty": body = "{}"; break;
            case "bad-limit": path = $"{prefix}/failed?limit=101"; body = null; break;
        }
        var reply = await host.SendAsync(user, path, body);
        reply.Code.ShouldBe(expected);
        reply.Text.ShouldBeEmpty();
        (await incident.Worker.PreviewAsync(incident.Item.RecordId)).ShouldNotBeNull().Audit.ShouldBeEmpty();
    }

    [Theory]
    [AutoData]
    public async Task InspectOnlyMappingNeverExposesMutations(Guid id)
    {
        await using var incident = new Incident(id);
        await incident.GivenOnlyTheBoardFailed();
        await using var host = new Host(incident.Management);
        var actor = Authorized();
        var work = $"{Prefix}/work/{incident.Item.RecordId}";
        (await host.SendAsync(actor, Prefix)).Code.ShouldBe(200);
        (await host.SendAsync(actor, work + "/resume", Request(incident.Item))).Code.ShouldBe(404);
        (await host.SendAsync(actor, Prefix + "/imports/native", """{"maximum":1}""")).Code.ShouldBe(404);
        (await incident.Worker.PreviewAsync(incident.Item.RecordId)).ShouldNotBeNull().Audit.ShouldBeEmpty();
    }

    [Theory]
    [AutoData]
    public async Task AcceptedResponseLinksToStatusAndNeverClaimsDelivery(Guid id)
    {
        await using var incident = new Incident(id);
        await incident.GivenOnlyTheBoardFailed();
        await using var host = new Host(incident.Management, writes: true);
        var actor = Authorized();
        var listing = await host.SendAsync(actor, Prefix + "/failed?limit=1");
        listing.Code.ShouldBe(200);
        listing.Text.ShouldNotContain("private");
        listing.Text.ShouldNotContain(id.ToString());
        listing.Text.ShouldContain(incident.Item.RecordId);
        var work = $"{Prefix}/work/{incident.Item.RecordId}";
        var preview = await host.SendAsync(actor, work);
        preview.Text.ShouldContain("Quarantined");
        var accepted = await host.SendAsync(actor, work + "/resume", Request(incident.Item));
        accepted.Code.ShouldBe(StatusCodes.Status202Accepted);
        accepted.Location.ShouldBe(work);
        accepted.Text.ShouldNotContain("Completed");
        accepted.Text.ShouldNotContain(Reason);
        (await host.SendAsync(actor, accepted.Location)).Text.ShouldContain("Pending");
        (await host.SendAsync(actor, work + "/resume", Request(incident.Item))).Text.ShouldBe(accepted.Text);
        (await incident.Worker.PreviewAsync(incident.Item.RecordId)).ShouldNotBeNull().Audit.ShouldHaveSingleItem();
    }

    [Theory]
    [AutoData]
    public async Task AnUnavailableIndexCannotLeakScopeOrDisableAnotherEndpoint(Guid id)
    {
        var store = new IncidentTests.LostReplyStore();
        await using var incident = new Incident(id, store: store);
        await incident.GivenOnlyTheBoardFailed();
        await using var available = new Incident(Guid.NewGuid());
        await available.GivenOnlyTheBoardFailed();
        var management = new Route66Management([new RecoveryManagementEndpoint(Owner, Board, incident.Worker),
            new RecoveryManagementEndpoint("sibling", Board, available.Worker)], Authorize);
        await using var host = new Host(management);
        var actor = Authorized();
        var page = await host.SendAsync(actor, Prefix + "/failed?limit=1");
        page.Code.ShouldBe(200);
        using var document = JsonDocument.Parse(page.Text);
        var after = document.RootElement.GetProperty("next").GetString().ShouldNotBeNull();
        after.ShouldNotContain(incident.Item.RecordId);
        store.Offline = true;
        var offline = await host.SendAsync(actor, Prefix + "/failed");
        offline.Code.ShouldBe(503);
        offline.Text.ShouldBeEmpty();
        var sibling = "/route66/sibling/order-board/failed";
        (await host.SendAsync(actor, sibling + "?after=" + after)).Code.ShouldBe(404);
        ((ClaimsIdentity)actor.Identity!).AddClaim(new Claim("grant", $"sibling/{Board}/Inspect"));
        (await host.SendAsync(actor, sibling + "?after=" + after)).Code.ShouldBe(400);
        (await host.SendAsync(actor, sibling)).Code.ShouldBe(200);
    }

    [Theory]
    [AutoData]
    public async Task ImportAcceptsOnlyTheConfiguredSourceAndNeverReturnsBrokerErrors(Guid id)
    {
        await using var incident = new Incident(id);
        await incident.GivenOnlyTheBoardFailed();
        var target = new RecoveryManagementEndpoint(Owner, Board, incident.Worker, importSource: "native",
            importer: new BrokenImporter(incident.Worker));
        await using var host = new Host(new Route66Management([target], Authorize, allowImport: true), import: true);
        var actor = Authorized();
        (await host.SendAsync(actor, Prefix + "/imports/wrong", """{"maximum":1}""")).Code.ShouldBe(404);
        (await host.SendAsync(actor, Prefix + "/imports/native", """{"maximum":200}""")).Code.ShouldBe(400);
        var failed = await host.SendAsync(actor, Prefix + "/imports/native", """{"maximum":1}""");
        failed.Code.ShouldBe(503);
        failed.Text.ShouldBeEmpty();
    }

    private static string Request(ManagedWork item, string? revision = null) =>
        JsonSerializer.Serialize(new { revision = revision ?? item.Revision, operationId = Operation, reason = Reason });

    private sealed class BrokenImporter(IBrokerRecovery recovery) : IDeadLetterImporter
    {
        public string EndpointId => Board;
        public IBrokerRecovery Recovery => recovery;
        public Task<int> ImportAsync(int maximum, CancellationToken cancellationToken = default) =>
            throw new IOException("private broker details");
    }

    // Exercise routing, authorisation and serialization in process without opening an HTTP port.
    private sealed class Host : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly RequestDelegate _pipeline;

        public Host(Route66Management management, bool map = true, bool writes = false, bool import = false)
        {
            var services = new ServiceCollection();
            services.AddSingleton(management);
            services.AddSingleton(_ => new System.Diagnostics.DiagnosticListener("management"));
            services.AddMetrics();
            services.AddLogging();
            services.AddRouting();
            services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("test", _ => { });
            services.AddAuthorizationBuilder().AddPolicy("operations", policy => policy.RequireClaim("entry", "granted"));
            _provider = services.BuildServiceProvider();
            var app = new ApplicationBuilder(_provider);
            app.UseRouting();
            app.UseAuthorization();
            app.UseEndpoints(e =>
            {
                if (map) e.MapRoute66Management("operations", allowResume: writes, allowImport: import);
            });
            _pipeline = app.Build();
        }

        public async Task<(int Code, string Text, string Location)> SendAsync(ClaimsPrincipal user, string url, string? body = null)
        {
            await using var scope = _provider.CreateAsyncScope();
            var http = new DefaultHttpContext { User = user, RequestServices = scope.ServiceProvider };
            var parts = url.Split('?');
            http.Request.Path = parts[0];
            if (parts.Length > 1) http.Request.QueryString = new QueryString("?" + parts[1]);
            http.Request.Method = body is null ? "GET" : "POST";
            http.Request.ContentType = "application/json";
            http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body ?? string.Empty));
            using var output = new MemoryStream();
            http.Response.Body = output;
            await _pipeline(http);
            return (http.Response.StatusCode, Encoding.UTF8.GetString(output.ToArray()), http.Response.Headers.Location.ToString());
        }

        public ValueTask DisposeAsync() => _provider.DisposeAsync();
    }

    private sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());
    }
}
