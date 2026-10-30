using AutoFixture.Xunit2;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaConfigurationTests
{
    [Theory]
    [AutoData]
    public void UseSagas_FromAppSettings_TakesTheSettingsAndTheStoresSection(SagaConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenAppSettings("""
                {
                  "Route66": {
                    "Sagas": {
                      "UnsentMessageResendInterval": "00:00:05",
                      "HandledMessageIdsToKeep": 3,
                      "SqlServer": {
                        "ConnectionString": "Server=localhost;Database=route66;Integrated Security=true",
                        "Schema": "sagas",
                        "TableName": "Checkout",
                        "EnsureCreated": true
                      }
                    }
                  }
                }
                """))
            .When(_ => fixture.WhenSagasAreAddedWithTheSqlServerStoreFromConfiguration())
            .Then(_ => fixture.ThenTheSagaSettingsShouldComeFromConfiguration())
            .And(_ => fixture.ThenTheStoreShouldBeBoundFromItsSection())
            .And(_ => fixture.ThenItsTableShouldBeCreatedBeforeAnythingElseStarts())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseSqlServerStore_FromConfigurationWithoutAConnectionString_FailsNamingTheSetting(SagaConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenAppSettings("""{ "Route66": { "Sagas": { "SqlServer": { "TableName": "Checkout" } } } }"""))
            .When(_ => fixture.WhenAddingSagasWithTheSqlServerStoreFromConfiguration())
            .Then(_ => fixture.ThenItShouldFailWith("Route66:Sagas:SqlServer:ConnectionString is required."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseSagas_WithAMisspeltSetting_FailsNamingIt(SagaConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenAppSettings("""{ "Route66": { "Sagas": { "HandledMessageIdsToKep": 3 } } }"""))
            .When(_ => fixture.WhenAddingSagasWithTheSqlServerStoreFromConfiguration())
            .Then(_ => fixture.ThenItShouldFailWith("Route66:Sagas:HandledMessageIdsToKep isn't a setting Route66 knows.*"))
            .BDDfy();
    }
}
