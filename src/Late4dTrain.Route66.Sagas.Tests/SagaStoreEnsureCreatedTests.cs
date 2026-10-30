using AutoFixture.Xunit2;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaStoreEnsureCreatedTests
{
    [Theory]
    [AutoData]
    public void EnsureCreated_RegistersTheSchemaServiceFirstAmongHostedServices(SagaStoreEnsureCreatedFixture fixture)
    {
        this.Given(_ => fixture.GivenAStoreThatRecordsSchemaCreation())
            .When(_ => fixture.WhenChoosingItWithEnsureCreatedTwice())
            .Then(_ => fixture.ThenTheSchemaServiceShouldBeTheFirstHostedServiceAndRegisteredOnce())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void EnsureCreated_WhenTheHostStarts_CreatesTheStoresSchema(SagaStoreEnsureCreatedFixture fixture)
    {
        this.Given(_ => fixture.GivenAStoreThatRecordsSchemaCreation())
            .When(_ => fixture.WhenChoosingItWithEnsureCreatedTwice())
            .And(_ => fixture.AndTheHostedServicesStart())
            .Then(_ => fixture.ThenTheSchemaShouldHaveBeenCreatedOnce())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void EnsureSagaStoreCreatedAsync_WithoutAHost_CreatesTheStoresSchema(SagaStoreEnsureCreatedFixture fixture)
    {
        this.Given(_ => fixture.GivenAStoreThatRecordsSchemaCreation())
            .When(_ => fixture.WhenChoosingItWithoutEnsureCreated())
            .And(_ => fixture.AndEnsuringTheSagaStoreIsCreatedFromTheServiceProvider())
            .Then(_ => fixture.ThenTheSchemaShouldHaveBeenCreatedOnce())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void EnsureSagaStoreCreatedAsync_ForAStoreThatCantCreateItsSchema_Throws(SagaStoreEnsureCreatedFixture fixture)
    {
        this.When(_ => fixture.WhenEnsuringAStoreWithoutASchemaOfItsOwnIsCreated())
            .Then(_ => fixture.ThenItShouldFailBecauseTheStoreCantCreateItsSchema())
            .BDDfy();
    }
}
