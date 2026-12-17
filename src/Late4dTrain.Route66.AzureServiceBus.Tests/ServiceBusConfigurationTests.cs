using AutoFixture.Xunit2;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class ServiceBusConfigurationTests
{
    [Theory]
    [InlineData("kitchen", "orders", "chef")]
    [InlineData("kitchen", "orders", null)]
    [InlineData("kitchen", null, "chef")]
    [InlineData("kitchen", null, "")]
    [InlineData("", "orders", "chef")]
    [InlineData(" ", null, null)]
    [InlineData(null, "orders", null)]
    [InlineData(null, null, "chef")]
    [InlineData(null, "orders", " ")]
    [InlineData(null, null, null)]
    public void Receive_AmbiguousOrIncompleteSource_FailsNamingTheRoute(string? queue, string? topic, string? subscription)
    {
        var fixture = new ServiceBusConfigurationFixture();
        this.Given(_ => fixture.GivenReceiveRoute("com.late4dtrain.dinner_is_ready", queue, topic, subscription))
            .When(_ => fixture.WhenAddingRoute66FromConfiguration())
            .Then(_ => fixture.ThenItShouldFailWith("Route66:AzureServiceBus:Receive:0*Queue*Topic*Subscription*"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_QueryFromAQueueWithASubscription_FailsNamingTheRoute(ServiceBusConfigurationFixture fixture, string queue, string subscription)
    {
        this.Given(_ => fixture.GivenReceiveRoute("com.late4dtrain.queries.menu.get.v1", queue, null, subscription))
            .When(_ => fixture.WhenAddingRoute66FromConfiguration())
            .Then(_ => fixture.ThenItShouldFailWith("Route66:AzureServiceBus:Receive:0*Queue*Subscription*"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseAzureServiceBus_FromAppSettings_AddsTheConfiguredRoutesToThoseInCode(ServiceBusConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenAppSettingsWithServiceBusRoutes())
            .When(_ => fixture.WhenRoute66IsAddedFromConfigurationWithARouteInCodeToo())
            .Then(_ => fixture.ThenEnsureCreatedShouldCreateWhatTheConfiguredAndCodedRoutesUse())
            .And(_ => fixture.ThenItShouldReceiveFrom("make-dinner", "dinner-events/Subscriptions/kitchen"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseAzureServiceBus_FromEnvironmentVariables_ReadsTheSameRoutes(ServiceBusConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenEnvironmentVariablesWithServiceBusRoutes())
            .When(_ => fixture.WhenRoute66IsAddedFromConfigurationWithARouteInCodeToo())
            .Then(_ => fixture.ThenItShouldReceiveFrom("make-dinner"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseAzureServiceBus_WithoutAConnectionString_FailsNamingTheSetting(ServiceBusConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenAppSettings("""{ "Route66": { "AzureServiceBus": { "MaxConcurrentMessages": 4 } } }"""))
            .When(_ => fixture.WhenAddingRoute66FromConfiguration())
            .Then(_ => fixture.ThenItShouldFailWith("Route66:AzureServiceBus:ConnectionString is required."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseAzureServiceBus_WithAMisspeltSetting_FailsNamingIt(ServiceBusConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenAppSettings("""{ "Route66": { "AzureServiceBus": { "ConnectionString": "x", "Sned": [] } } }"""))
            .When(_ => fixture.WhenAddingRoute66FromConfiguration())
            .Then(_ => fixture.ThenItShouldFailWith("Route66:AzureServiceBus:Sned isn't a setting Route66 knows.*"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseAzureServiceBus_WithASendRouteForAnEvent_FailsNamingTheRoute(ServiceBusConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenAppSettings("""
                { "Route66": { "AzureServiceBus": {
                  "ConnectionString": "Endpoint=sb://route66-tests.servicebus.windows.net/;SharedAccessKeyName=x;SharedAccessKey=eA==",
                  "Send": [ { "MessageType": "com.late4dtrain.dinner_is_ready", "Queue": "dinner-is-ready" } ] } } }
                """))
            .When(_ => fixture.WhenAddingRoute66FromConfiguration())
            .Then(_ => fixture.ThenItShouldFailWith("Route66:AzureServiceBus:Send:0:MessageType names *DinnerIsReady, which isn't a command."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseAzureServiceBus_WithoutConnectionStringOrConfiguration_SaysHowToGiveIt(ServiceBusConfigurationFixture fixture)
    {
        this.When(_ => fixture.WhenUseAzureServiceBusIsCalledWithoutAConnectionStringOrConfiguration())
            .Then(_ => fixture.ThenItShouldFailWith("UseAzureServiceBus without a connection string reads its settings from configuration, but AddRoute66 wasn't given any.*"))
            .BDDfy();
    }
}
