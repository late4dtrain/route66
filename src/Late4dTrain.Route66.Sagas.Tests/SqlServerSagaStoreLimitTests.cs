using AutoFixture.Xunit2;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

// SQL Server's columns hold a saga name of 200 characters and a key of 250, and SqlClient would silently cut anything
// longer, so the store refuses it. These tests need no database: they only see whether the store got as far as connecting.
public class SqlServerSagaStoreLimitTests
{
    [Theory]
    [InlineAutoData(SagaStoreOperation.Find)]
    [InlineAutoData(SagaStoreOperation.Insert)]
    [InlineAutoData(SagaStoreOperation.Update)]
    [InlineAutoData(SagaStoreOperation.Delete)]
    public void AnOperation_WithAKeyLongerThanTheColumn_IsRefusedBeforeTheDatabaseIsTouched(SagaStoreOperation operation, SqlServerSagaStoreLimitFixture fixture)
    {
        this.Given(_ => fixture.GivenAStoreWhoseServerCannotBeReached())
            .When(_ => fixture.WhenUsingItWithAKeyOfLength(operation, 251))
            .Then(_ => fixture.ThenItShouldBeRefusedBecauseTheKeyIsTooLong(250))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(SagaStoreOperation.Find)]
    [InlineAutoData(SagaStoreOperation.Insert)]
    [InlineAutoData(SagaStoreOperation.Update)]
    [InlineAutoData(SagaStoreOperation.Delete)]
    public void AnOperation_WithANameLongerThanTheColumn_IsRefusedBeforeTheDatabaseIsTouched(SagaStoreOperation operation, SqlServerSagaStoreLimitFixture fixture)
    {
        this.Given(_ => fixture.GivenAStoreWhoseServerCannotBeReached())
            .When(_ => fixture.WhenUsingItWithANameOfLength(operation, 201))
            .Then(_ => fixture.ThenItShouldBeRefusedBecauseTheNameIsTooLong(200))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AKeyTooLongToStore_IsNotRepeatedInTheMessage(SqlServerSagaStoreLimitFixture fixture)
    {
        this.Given(_ => fixture.GivenAStoreWhoseServerCannotBeReached())
            .When(_ => fixture.WhenUsingItWithAKeyOfTheWrongLengthToStore())
            .Then(_ => fixture.ThenTheMessageShouldNotRepeatTheKey())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(SagaStoreOperation.Find)]
    [InlineAutoData(SagaStoreOperation.Insert)]
    public void AnOperation_WithAKeyExactlyTheColumnsLength_IsNotRefused(SagaStoreOperation operation, SqlServerSagaStoreLimitFixture fixture)
    {
        this.Given(_ => fixture.GivenAStoreWhoseServerCannotBeReached())
            .When(_ => fixture.WhenUsingItWithAKeyOfLength(operation, 250))
            .Then(_ => fixture.ThenItShouldGoOnToTheServer())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(SagaStoreOperation.Find)]
    [InlineAutoData(SagaStoreOperation.Insert)]
    public void AnOperation_WithANameExactlyTheColumnsLength_IsNotRefused(SagaStoreOperation operation, SqlServerSagaStoreLimitFixture fixture)
    {
        this.Given(_ => fixture.GivenAStoreWhoseServerCannotBeReached())
            .When(_ => fixture.WhenUsingItWithANameOfLength(operation, 200))
            .Then(_ => fixture.ThenItShouldGoOnToTheServer())
            .BDDfy();
    }
}
