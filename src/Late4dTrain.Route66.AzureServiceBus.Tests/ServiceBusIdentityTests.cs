using AutoFixture.Xunit2;
using Azure;
using Azure.Core;
using Azure.Messaging.ServiceBus.Administration;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Testing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit.Abstractions;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class ServiceBusIdentityTests(ITestOutputHelper output)
{
    // The live launcher invokes this once in the setup process and again as part of the full suite.
    // A delivery-only process may not create queues. The namespace itself owns live entity cleanup.
    [Trait("Category", "Integration")]
    [ServiceBusNamespaceTheory]
    [AutoData]
    public async Task NamespaceSetupIsIsolatedFromDelivery(Guid id)
    {
        var settings = new ServiceBusTestSettings();
        if (settings.IsLocal)
        {
            var queue = settings.Entity("setup");
            var admin = settings.Administration();
            await admin.CreateQueueAsync(queue);
            try
            {
                (await admin.QueueExistsAsync(queue)).Value.ShouldBeTrue();
            }
            finally
            {
                await admin.DeleteQueueAsync(queue);
            }
        }
        else if (settings.IsSetup)
        {
            var admin = await settings.ReadySetupClientAsync();
            await admin.CreateQueueAsync(settings.Entity("batch"));
            await admin.CreateQueueAsync(new CreateQueueOptions(settings.Entity("short-lock"))
            {
                LockDuration = TimeSpan.FromSeconds(5)
            });
            await admin.CreateQueueAsync(settings.Entity("orders-queue"));
            await admin.CreateTopicAsync(settings.Entity("orders-topic"));
            await admin.CreateSubscriptionAsync(settings.Entity("orders-topic"), "projection");
            await new ServiceBusNamespaceFixture().ProvisionDinnerEntitiesAsync();
            await ServiceBusEndpointNamespaceTests.ProvisionSessionSubscriptionsAsync(output);
            await ServiceBusQueryNamespaceFixture.ProvisionQueryQueuesAsync(settings);
        }
        else
        {
            await settings.VerifyAdministrationDeniedAsync(id);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyTheIntendedRoleCanUseTheSuppliedCredential(bool setup)
    {
        var values = Identity(setup);
        var settings = new ServiceBusTestSettings(k => values.GetValueOrDefault(k));
        settings.IsLocal.ShouldBeFalse();
        settings.IsSetup.ShouldBe(setup);
        settings.Entity("board").ShouldBe("route66-board");
        if (setup) Assert.Throws<InvalidOperationException>(() => settings.Client());
        else Assert.Throws<InvalidOperationException>(() => settings.Administration());

        var factory = new AdministrationFactory();
        var services = new ServiceCollection();
        services.AddSingleton<ServiceBusAdministrationClientFactory>(factory);
        services.AddRoute66(routes => settings.Register(routes,
            bus => bus.Send<ServiceBusNamespaceFixture.MakeDinner>().To(settings.Entity("batch")), create: true));
        await using var provider = services.BuildServiceProvider();
        await provider.EnsureServiceBusEntitiesCreatedAsync();
        factory.Client.Queues.Contains("route66-batch").ShouldBe(setup);
    }

    private sealed class AdministrationFactory : ServiceBusAdministrationClientFactory
    {
        public InMemoryServiceBusAdministrationClient Client { get; } = new();

        public override ServiceBusAdministrationClient Create(string fullyQualifiedNamespace, TokenCredential credential)
        {
            fullyQualifiedNamespace.ShouldBe("route66-sb-v0-0-1-pre-1-2387bd7c7a12d3a0aba7.servicebus.windows.net");
            credential.ShouldBeOfType<LiveAzureCredential>();
            return Client;
        }
    }

    [Theory]
    [InlineData("ROUTE66_SERVICEBUS_CONNECTION_STRING", "unexpected")]
    [InlineData("ROUTE66_LIVE_BUS_NAMESPACE", "localhost")]
    [InlineData("ROUTE66_LIVE_BUS_NAMESPACE", "route66-sb-manual-0123456789abcdefabcd.servicebus.windows.net.example")]
    [InlineData("ROUTE66_LIVE_BUS_NAMESPACE", "route66-sb-v0-0-1--pre-0123456789abcdefabcd.servicebus.windows.net")]
    [InlineData("ROUTE66_LIVE_BUS_NAMESPACE", "route66-sb-v0-0-1-pre-0123456789abcdefabcd.database.windows.net")]
    [InlineData("ROUTE66_LIVE_BUS_NAMESPACE", "route66-sb-v0-0-1-pre-0123456789abcdefabc.servicebus.windows.net")]
    [InlineData("ROUTE66_LIVE_BUS_ADMIN_TOKEN", "unexpected")]
    [InlineData("ROUTE66_LIVE_BUS_ADMIN_NAMESPACE", "unexpected")]
    [InlineData("ROUTE66_LIVE_BUS_PRINCIPAL", "00000000-0000-0000-0000-000000000000")]
    [InlineData("ROUTE66_LIVE_BUS_CLIENT_ID", "")]
    [InlineData("ROUTE66_LIVE_BUS_TENANT_ID", "invalid-id")]
    [InlineData("ROUTE66_LIVE_BUS_EXPIRES", "999999999999999999")]
    [InlineData("ROUTE66_LIVE_BUS_EXPIRES", "0")]
    [InlineData("ROUTE66_LIVE_BUS_TOKEN", "has whitespace")]
    public void MixedOrMalformedProfilesFailWithoutLoggingInputs(string key, string value)
    {
        var values = Identity(false);
        values[key] = value;
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceBusTestSettings(k => values.GetValueOrDefault(k)));
        error.Message.ShouldNotContain(values["ROUTE66_LIVE_BUS_TOKEN"]);
    }

    [Fact]
    public async Task ScopeTenantCancellationAndExpiryApplyOnEveryCredentialRequest()
    {
        var values = Identity(false);
        var now = DateTimeOffset.UtcNow;
        var token = LiveAccessToken.Read("ROUTE66_LIVE_BUS", k => values.GetValueOrDefault(k), () => now);
        const string scope = "https://servicebus.azure.net/.default";
        var credential = new LiveAzureCredential(token, scope);
        var request = new TokenRequestContext([scope]);
        (await credential.GetTokenAsync(request, default)).ExpiresOn.ShouldBe(token.ExpiresOn);
        Assert.Throws<InvalidOperationException>(() => credential.GetToken(new TokenRequestContext(["https://storage.azure.com/.default"]), default));
        Assert.Throws<InvalidOperationException>(() => credential.GetToken(new TokenRequestContext([scope], tenantId: Guid.NewGuid().ToString()), default));
        Assert.Throws<OperationCanceledException>(() => credential.GetToken(request, new CancellationToken(true)));
        now = token.ExpiresOn.AddSeconds(-60);
        Assert.Throws<InvalidOperationException>(() => credential.GetToken(request, default));
    }

    [Fact]
    public async Task ReadinessEnumeratesOnlyTheFirstPageAndRetriesOnlyAuthorizationPropagation()
    {
        var calls = 0;
        IEnumerable<Page<string>> Pages()
        {
            switch (++calls)
            {
                case 1: throw new UnauthorizedAccessException();
                case 2: throw new RequestFailedException(401, "pending");
                case 3: throw new RequestFailedException(403, "pending");
            }
            yield return Page<string>.FromValues([], null, null!);
            throw new InvalidOperationException("Unexpected second page.");
        }

        await SetupCredential().WaitForReadAccessAsync(ct =>
        {
            ct.CanBeCanceled.ShouldBeTrue();
            return AsyncPageable<string>.FromPages(Pages());
        }, retryDelay: TimeSpan.Zero);
        calls.ShouldBe(4);
    }

    [Theory]
    [InlineData(403, 30)]
    [InlineData(404, 1)]
    [InlineData(500, 1)]
    public async Task TerminalReadinessFailuresBlockSetup(int status, int attempts)
    {
        var calls = 0;
        var error = await Assert.ThrowsAsync<RequestFailedException>(() =>
            SetupCredential().WaitForReadAccessAsync<string>(_ =>
            {
                calls++;
                throw new RequestFailedException(status, "unavailable");
            }, retryDelay: TimeSpan.Zero));
        error.Status.ShouldBe(status);
        calls.ShouldBe(attempts);
    }

    [Fact]
    public async Task ReadinessRequiresAServiceResponseBeforeSetup()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SetupCredential().WaitForReadAccessAsync(_ => AsyncPageable<string>.FromPages([])));
    }

    [Fact]
    public async Task CancelledOrExpiringSetupNeverStartsARead()
    {
        static AsyncPageable<string> Unexpected(CancellationToken _) => throw new IOException();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            SetupCredential().WaitForReadAccessAsync(Unexpected, new CancellationToken(true)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SetupCredential(seconds: 75).WaitForReadAccessAsync(Unexpected));
    }

    [Fact]
    public async Task SetupCanReadAnEmptyNamespaceThroughTheRealAdministrationPipeline()
    {
        using var handler = new EmptyNamespace();
        using var http = new HttpClient(handler);
        var credential = SetupCredential(86400);
        var client = new ServiceBusAdministrationClient(
            "route66-sb-manual-0123456789abcdefabcd.servicebus.windows.net", credential,
            new ServiceBusAdministrationClientOptions { Transport = new Azure.Core.Pipeline.HttpClientTransport(http) });
        await ServiceBusTestSettings.WaitForNamespaceAsync(credential, client);
        handler.Reads.ShouldBe(1);
    }

    private sealed class EmptyNamespace : HttpMessageHandler
    {
        public int Reads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Method.ShouldBe(HttpMethod.Get);
            request.Headers.Authorization!.Scheme.ShouldBe("Bearer");
            request.RequestUri!.AbsolutePath.ShouldBe("/$namespaceinfo");
            Reads++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    <entry xmlns="http://www.w3.org/2005/Atom">
                      <content type="application/xml">
                        <NamespaceInfo xmlns="http://schemas.microsoft.com/netservices/2010/10/servicebus/connect">
                          <Name>route66</Name>
                        </NamespaceInfo>
                      </content>
                    </entry>
                    """,
                    System.Text.Encoding.UTF8, "application/atom+xml")
            });
        }
    }

    private static LiveAzureCredential SetupCredential(int seconds = 600)
    {
        var values = Identity(true);
        values["ROUTE66_LIVE_BUS_ADMIN_EXPIRES"] = DateTimeOffset.UtcNow.AddSeconds(seconds).ToUnixTimeSeconds().ToString();
        return new LiveAzureCredential(LiveAccessToken.Read("ROUTE66_LIVE_BUS_ADMIN", k => values.GetValueOrDefault(k)),
            "https://servicebus.azure.net/.default");
    }

    private static Dictionary<string, string> Identity(bool setup)
    {
        var prefix = setup ? "ROUTE66_LIVE_BUS_ADMIN" : "ROUTE66_LIVE_BUS";
        return new Dictionary<string, string>
        {
            [prefix + "_NAMESPACE"] = "route66-sb-v0-0-1-pre-1-2387bd7c7a12d3a0aba7.servicebus.windows.net",
            [prefix + "_PRINCIPAL"] = Guid.NewGuid().ToString(),
            [prefix + "_TENANT_ID"] = Guid.NewGuid().ToString(),
            [prefix + "_CLIENT_ID"] = Guid.NewGuid().ToString(),
            [prefix + "_TOKEN"] = Guid.NewGuid().ToString(),
            [prefix + "_EXPIRES"] = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds().ToString()
        };
    }
}
