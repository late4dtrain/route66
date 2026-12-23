using AutoFixture.Xunit2;
using Azure.Core;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Sagas.AzureTableStorage;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class AzureTableCredentialTests
{
    private const string Service = "https://r66t2387bd7c7a12d3a0aba7.table.core.windows.net/";

    [Theory]
    [AutoData]
    public void EndpointAndApplicationCredentialResolveWithoutAuthenticating(SagaStoreRegistrationFixture fixture)
    {
        this.When(_ => fixture.WhenChoosingTheStore(sagas =>
            sagas.UseAzureTableStorageStore(new Uri(Service), new OfflineCredential())))
            .Then(_ => fixture.ThenTheSagaStoreShouldBeA<AzureTableSagaStateStore>())
            .BDDfy();
    }

    [Fact]
    public void AConfiguredEndpointTakesItsCredentialFromCodeAtRegistration()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Route66:Sagas:Store:Endpoint"] = Service,
            ["Route66:Sagas:Store:TableName"] = "TestSagas"
        }).Build();
        AzureTableSagaStoreOptions? captured = null;
        var services = new ServiceCollection();
        services.AddRoute66(config.GetSection("Route66"), routes => routes.UseSagas(sagas =>
            sagas.UseAzureTableStorageStore(options =>
            {
                options.Credential = new OfflineCredential();
                captured = options;
            })));
        captured!.Endpoint.ShouldBe(new Uri(Service));
        captured.TableName.ShouldBe("TestSagas");
        captured.Credential = null;
        captured.Endpoint = null;
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ISagaStateStore>().ShouldBeOfType<AzureTableSagaStateStore>();
    }

    [Theory]
    [InlineData(null, true, false, "Endpoint")]
    [InlineData(Service, false, false, "Credential")]
    [InlineData(Service, true, true, "ConnectionString")]
    [InlineData("relative", true, false, "Endpoint")]
    [InlineData("http://example.invalid", true, false, "Endpoint")]
    [InlineData("https://user@example.invalid", true, false, "Endpoint")]
    [InlineData("https://example.invalid/path", true, false, "Endpoint")]
    [InlineData("https://example.invalid?private", true, false, "Endpoint")]
    [InlineData("https://example.invalid#private", true, false, "Endpoint")]
    public void RejectsIncompleteOrMixedCredentialsWithoutPrintingInputs(string? endpoint, bool credential, bool local, string setting)
    {
        var options = new AzureTableSagaStoreOptions
        {
            Endpoint = endpoint is null ? null : new Uri(endpoint, UriKind.RelativeOrAbsolute),
            Credential = credential ? new OfflineCredential() : null,
            ConnectionString = local ? "private" : string.Empty
        };
        var error = Assert.Throws<InvalidOperationException>(() => new AzureTableSagaStateStore(options));
        error.Message.ShouldContain("Sagas:Store:" + setting);
        error.Message.ShouldNotContain("private");
    }

    [Fact]
    public async Task LocalTablePreparationDoesNotConstructAClientOrProbeTheService()
    {
        var options = AzureTableTestSettings.Options("Test", key => key == DurableStores.AzureTablesVariable ? "local" : null);
        (await AzureTableTestSettings.PrepareAsync(options)).ShouldBeSameAs(options);
    }

    private sealed class EmptyTables : HttpMessageHandler
    {
        public int Reads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Method.ShouldBe(HttpMethod.Get);
            request.Headers.Authorization!.Scheme.ShouldBe("Bearer");
            request.RequestUri!.AbsolutePath.ShouldBe("/Tables");
            Reads++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"value":[]}""", System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public async Task LiveFixturesRequireAnIsolatedTargetAndStorageAudience()
    {
        var values = new Dictionary<string, string>
        {
            ["ROUTE66_LIVE_TABLES_ENDPOINT"] = Service,
            ["ROUTE66_LIVE_TABLES_PRINCIPAL"] = Guid.NewGuid().ToString(),
            ["ROUTE66_LIVE_TABLES_CLIENT_ID"] = Guid.NewGuid().ToString(),
            ["ROUTE66_LIVE_TABLES_TENANT_ID"] = Guid.NewGuid().ToString(),
            ["ROUTE66_LIVE_TABLES_TOKEN"] = Guid.NewGuid().ToString(),
            ["ROUTE66_LIVE_TABLES_EXPIRES"] = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds().ToString()
        };
        AzureTableSagaStoreOptions Options() => AzureTableTestSettings.Options("Test", k => values.GetValueOrDefault(k));
        var options = Options();
        using var handler = new EmptyTables();
        using var http = new HttpClient(handler);
        await AzureTableTestSettings.PrepareAsync(options, new Azure.Data.Tables.TableClientOptions
        {
            Transport = new Azure.Core.Pipeline.HttpClientTransport(http)
        });
        handler.Reads.ShouldBe(1);
        options.ConnectionString.ShouldBeEmpty();
        options.Endpoint.ShouldBe(new Uri(Service));
        var credential = options.Credential.ShouldNotBeNull();
        var token = await credential.GetTokenAsync(new TokenRequestContext(["https://storage.azure.com/.default"]), default);
        token.ExpiresOn.ShouldBeGreaterThan(DateTimeOffset.UtcNow);
        Assert.Throws<InvalidOperationException>(() =>
            credential.GetToken(new TokenRequestContext(["https://servicebus.azure.net/.default"]), default));
        values[DurableStores.AzureTablesVariable] = "unexpected";
        Assert.Throws<InvalidOperationException>(Options);
        values.Remove(DurableStores.AzureTablesVariable);
        string[] invalidEndpoints =
        [
            "https://localhost", Service + "other", Service.TrimEnd('/') + ".example",
            "https://r66tv0-0-1-pre-1-2387bd7c7a12d3a0aba7.table.core.windows.net"
        ];
        foreach (var invalid in invalidEndpoints)
        {
            values["ROUTE66_LIVE_TABLES_ENDPOINT"] = invalid;
            Assert.Throws<InvalidOperationException>(Options);
        }
        values.Remove("ROUTE66_LIVE_TABLES_ENDPOINT");
        Assert.Throws<InvalidOperationException>(Options);
    }

    private sealed class OfflineCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected token request.");

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected token request.");
    }
}
