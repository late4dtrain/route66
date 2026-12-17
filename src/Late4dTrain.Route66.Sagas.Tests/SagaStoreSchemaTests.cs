using AutoFixture.Xunit2;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

// What EnsureCreatedAsync must do for every store: create what the store needs where nothing exists, and leave it alone
// when it does. Each store's fixture points it at names nothing has used yet.
public abstract class SagaStoreSchemaTests<TFixture> where TFixture : SagaStoreSchemaFixture
{
    [SkippableTheory]
    [AutoData]
    public void EnsureCreatedAsync_WhereNothingExistsYet_CreatesEverythingTheStoreNeeds(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenAStoreWhoseTableOrCollectionDoesNotExistYet())
            .When(_ => fixture.WhenEnsuringItIsCreated())
            .Then(_ => fixture.ThenSagasCanBeStoredFoundAndLookedUpForUnsentMessages())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void EnsureCreatedAsync_WhenEverythingExists_LeavesItAndItsDataAlone(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenAStoreWhoseTableOrCollectionDoesNotExistYet())
            .When(_ => fixture.WhenEnsuringItIsCreated())
            .And(_ => fixture.AndASagaIsStored())
            .And(_ => fixture.AndEnsuringItIsCreatedAgain())
            .Then(_ => fixture.ThenTheSagaShouldStillBeThere())
            .BDDfy();
    }
}

public class InMemorySagaStoreSchemaTests : SagaStoreSchemaTests<InMemorySagaStoreSchemaFixture>
{
}

[Trait("Category", "Integration")]
public class SqlServerSagaStoreSchemaTests : SagaStoreSchemaTests<SqlServerSagaStoreSchemaFixture>
{
}

[Trait("Category", "Integration")]
public class PostgreSqlSagaStoreSchemaTests : SagaStoreSchemaTests<PostgreSqlSagaStoreSchemaFixture>
{
}

[Trait("Category", "Integration")]
public class MongoDbSagaStoreSchemaTests : SagaStoreSchemaTests<MongoDbSagaStoreSchemaFixture>
{
}

[Trait("Category", "Integration")]
public class AzureTableSagaStoreSchemaTests : SagaStoreSchemaTests<AzureTableSagaStoreSchemaFixture>
{
}
