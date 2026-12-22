using AutoFixture.Xunit2;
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
            var admin = settings.Administration();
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
            fullyQualifiedNamespace.ShouldBe("route66-tests-0123456789abcdefabcd.servicebus.windows.net");
            credential.ShouldBeOfType<LiveAzureCredential>();
            return Client;
        }
    }

    [Theory]
    [InlineData("ROUTE66_SERVICEBUS_CONNECTION_STRING", "unexpected")]
    [InlineData("ROUTE66_LIVE_BUS_NAMESPACE", "localhost")]
    [InlineData("ROUTE66_LIVE_BUS_NAMESPACE", "route66-tests-0123456789abcdefabcd.servicebus.windows.net.example")]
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

    private static Dictionary<string, string> Identity(bool setup)
    {
        var prefix = setup ? "ROUTE66_LIVE_BUS_ADMIN" : "ROUTE66_LIVE_BUS";
        return new Dictionary<string, string>
        {
            [prefix + "_NAMESPACE"] = "route66-tests-0123456789abcdefabcd.servicebus.windows.net",
            [prefix + "_PRINCIPAL"] = Guid.NewGuid().ToString(),
            [prefix + "_TENANT_ID"] = Guid.NewGuid().ToString(),
            [prefix + "_CLIENT_ID"] = Guid.NewGuid().ToString(),
            [prefix + "_TOKEN"] = Guid.NewGuid().ToString(),
            [prefix + "_EXPIRES"] = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds().ToString()
        };
    }
}
