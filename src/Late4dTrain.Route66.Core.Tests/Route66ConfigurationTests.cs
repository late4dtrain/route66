using AutoFixture.Xunit2;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class Route66ConfigurationTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData(null, " ")]
    [InlineData("Name", "orders")]
    public void OptionalSettingsRejectEmptyOrStructuredValues(string? child, string? value)
    {
        const string path = "Route66:Test:Endpoint";
        var data = new Dictionary<string, string?> { [path] = value, ["Route66:Test:Queue"] = "orders" };
        if (child is not null)
        {
            data[$"{path}:{child}"] = "nested";
        }
        var section = new ConfigurationBuilder().AddInMemoryCollection(data).Build().GetSection("Route66:Test");
        section.GetOptionalSetting("Missing").ShouldBeNull();
        section.GetOptionalSetting("queue").ShouldBe("orders");
        Assert.Throws<InvalidOperationException>(() => section.GetOptionalSetting("Endpoint")).Message.ShouldContain(path);
    }

    [Theory]
    [InlineData("RequireHandler", "Enabled", null)]
    [InlineData("RequireHandler", null, null)]
    [InlineData("RequireRoute", null, "")]
    [InlineData("RequireRoute", "0", "true")]
    [InlineData("ProducerOnly", null, "yes")]
    public void MalformedSwitchesFailWithTheSettingPath(string name, string? child, string? value)
    {
        var path = "Route66:Test:" + name;
        var data = new Dictionary<string, string?> { [path] = value };
        if (child is not null)
        {
            data[$"{path}:{child}"] = "true";
        }
        var section = new ConfigurationBuilder().AddInMemoryCollection(data).Build().GetSection("Route66:Test");
        Assert.Throws<InvalidOperationException>(() => section.GetOptionalFlag(name)).Message.ShouldContain(path);
    }

    [Theory]
    [AutoData]
    public void AddRoute66_FromAppSettings_TakesTheSourcePrefixAndHandledMessageWindow(Route66ConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnAppSettingsFile("""
                {
                  "Route66": {
                    "Source": "https://late4dtrain.com/kitchen",
                    "MessageTypePrefix": "com.late4dtrain",
                    "RememberHandledMessagesFor": "01:00:00"
                  }
                }
                """))
            .When(_ => fixture.WhenRoute66IsAddedFromTheConfiguration())
            .Then(_ => fixture.ThenMessagesShouldBeSentFrom("https://late4dtrain.com/kitchen"))
            .And(_ => fixture.ThenMessageTypesShouldBeNamedWithThePrefix("com.late4dtrain.place_order"))
            .And(_ => fixture.ThenHandledMessagesShouldBeRemembered())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AddRoute66_FromEnvironmentVariables_TakesTheSameSettings(Route66ConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenEnvironmentVariablesForTheSourceAndPrefix())
            .When(_ => fixture.WhenRoute66IsAddedFromTheConfiguration())
            .Then(_ => fixture.ThenMessagesShouldBeSentFrom("https://late4dtrain.com/kitchen"))
            .And(_ => fixture.ThenMessageTypesShouldBeNamedWithThePrefix("com.late4dtrain.place_order"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AddRoute66_WithAMisspeltSetting_FailsNamingIt(Route66ConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnAppSettingsFile("""{ "Route66": { "MessageTypePrefx": "com.late4dtrain" } }"""))
            .When(_ => fixture.WhenAddingRoute66FromTheConfiguration())
            .Then(_ => fixture.ThenItShouldFailWith("Route66:MessageTypePrefx isn't a setting Route66 knows.*"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void GetMessageType_FindsATypeWithAHandlerByItsName(Route66ConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnAppSettingsFile("""{ "Route66": { "MessageTypePrefix": "com.late4dtrain" } }"""))
            .And(_ => fixture.GivenAHandlerForPlaceOrder())
            .When(_ => fixture.WhenARouteNames("com.late4dtrain.place_order"))
            .Then(_ => fixture.ThenTheRouteShouldFind<Route66ConfigurationFixture.PlaceOrder>())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void GetMessageType_FindsATypeWithoutAHandlerInAMessageTypeAssembly(Route66ConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnAppSettingsFile("""{ "Route66": { "MessageTypeAssemblies": [ "Late4dTrain.Route66.Core.Tests" ] } }"""))
            .When(_ => fixture.WhenARouteNames("com.late4dtrain.billing.invoice_sent.v1"))
            .Then(_ => fixture.ThenTheRouteShouldFind<Route66ConfigurationFixture.InvoiceSent>())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void GetMessageType_ForANameNothingHas_FailsNamingTheSetting(Route66ConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnAppSettingsFile("""{ "Route66": { "MessageTypePrefix": "com.late4dtrain" } }"""))
            .When(_ => fixture.WhenARouteNames("com.late4dtrain.make_breakfast"))
            .Then(_ => fixture.ThenItShouldFailWith("Route66:Test:Send:0:MessageType is \"com.late4dtrain.make_breakfast\", but no message type has that name.*"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void GetMessageType_ForANameTwoTypesHave_FailsNamingBoth(Route66ConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnAppSettingsFile("""{ "Route66": { "MessageTypeAssemblies": [ "Late4dTrain.Route66.Core.Tests" ] } }"""))
            .When(_ => fixture.WhenARouteNames("com.late4dtrain.both.closed"))
            .Then(_ => fixture.ThenItShouldFailWith("*names more than one message type: *Kitchen+Closed*Till+Closed*"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AddRoute66_WithAMessageTypeAssemblyThatDoesntExist_FailsNamingIt(Route66ConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnAppSettingsFile("""{ "Route66": { "MessageTypeAssemblies": [ "Late4dTrain.Nowhere" ] } }"""))
            .When(_ => fixture.WhenAddingRoute66FromTheConfiguration())
            .Then(_ => fixture.ThenItShouldFailWith("Route66:MessageTypeAssemblies:0 is \"Late4dTrain.Nowhere\", which can't be loaded:*"))
            .BDDfy();
    }
}
