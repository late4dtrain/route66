using AutoFixture.Xunit2;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Sagas.AzureTableStorage;
using Late4dTrain.Route66.Sagas.MongoDb;
using Late4dTrain.Route66.Sagas.PostgreSql;
using Late4dTrain.Route66.Sagas.SqlServer;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaStoreRegistrationTests
{
    [Theory]
    [AutoData]
    public void UseSqlServerStore_MakesItTheSagaStore(SagaStoreRegistrationFixture fixture)
    {
        this.When(_ => fixture.WhenChoosingTheStore(sagas => sagas.UseSqlServerStore("Server=route66-tests.invalid;Database=route66;Integrated Security=true")))
            .Then(_ => fixture.ThenTheSagaStoreShouldBeA<SqlServerSagaStateStore>())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UsePostgreSqlStore_MakesItTheSagaStore(SagaStoreRegistrationFixture fixture)
    {
        this.When(_ => fixture.WhenChoosingTheStore(sagas => sagas.UsePostgreSqlStore("Host=route66-tests.invalid;Database=route66")))
            .Then(_ => fixture.ThenTheSagaStoreShouldBeA<PostgreSqlSagaStateStore>())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseMongoDbStore_MakesItTheSagaStore(SagaStoreRegistrationFixture fixture)
    {
        this.When(_ => fixture.WhenChoosingTheStore(sagas => sagas.UseMongoDbStore("mongodb://route66-tests.invalid:27017")))
            .Then(_ => fixture.ThenTheSagaStoreShouldBeA<MongoDbSagaStateStore>())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseAzureTableStorageStore_MakesItTheSagaStore(SagaStoreRegistrationFixture fixture)
    {
        this.When(_ => fixture.WhenChoosingTheStore(sagas => sagas.UseAzureTableStorageStore("UseDevelopmentStorage=true")))
            .Then(_ => fixture.ThenTheSagaStoreShouldBeA<AzureTableSagaStateStore>())
            .BDDfy();
    }
}
