using AutoFixture.Xunit2;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

// The behaviour every saga store must have. A store's test class derives from this with its own fixture.
public abstract class SagaStateStoreContractTests<TFixture> where TFixture : SagaStateStoreContractFixture
{
    [Theory]
    [AutoData]
    public void FindAsync_WhenNothingIsStored_ReturnsNull(TFixture fixture)
    {
        this.Given(_ => fixture.GivenAnEmptyStore())
            .When(_ => fixture.WhenFindingTheSaga())
            .Then(_ => fixture.ThenNothingShouldBeFound())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void InsertAsync_ThenFindAsync_ReturnsTheStateWithAVersion(TFixture fixture)
    {
        this.Given(_ => fixture.GivenAnEmptyStore())
            .When(_ => fixture.WhenInsertingTheSagaWith("""{"Step":1}"""))
            .And(_ => fixture.AndFindingTheSaga())
            .Then(_ => fixture.ThenTheStoredStateShouldBe("""{"Step":1}"""))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void InsertAsync_WhenTheSagaAlreadyExists_ThrowsAConflictAndKeepsTheFirstState(TFixture fixture)
    {
        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenInsertingTheSagaAgainWith("""{"Step":99}"""))
            .Then(_ => fixture.ThenItShouldFailWithAConflict())
            .And(_ => fixture.ThenTheStoredStateShouldStillBe("""{"Step":1}"""))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UpdateAsync_WithTheVersionThatWasLoaded_StoresTheNewStateWithANewVersion(TFixture fixture)
    {
        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenUpdatingTheLoadedSagaTo("""{"Step":2}"""))
            .Then(_ => fixture.ThenTheStoredStateShouldStillBe("""{"Step":2}"""))
            .And(_ => fixture.ThenTheVersionShouldHaveChanged())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UpdateAsync_WithAStaleVersion_ThrowsAConflictAndKeepsTheNewerState(TFixture fixture)
    {
        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenAnotherMessageUpdatesItFirstTo("""{"Step":2}"""))
            .And(_ => fixture.AndUpdatingTheSagaLoadedEarlierTo("""{"Step":3}"""))
            .Then(_ => fixture.ThenItShouldFailWithAConflict())
            .And(_ => fixture.ThenTheStoredStateShouldStillBe("""{"Step":2}"""))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UpdateAsync_WhenTheSagaWasDeleted_ThrowsAConflict(TFixture fixture)
    {
        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenAnotherMessageDeletesItFirst())
            .And(_ => fixture.AndUpdatingTheSagaLoadedEarlierTo("""{"Step":3}"""))
            .Then(_ => fixture.ThenItShouldFailWithAConflict())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void DeleteAsync_WithTheVersionThatWasLoaded_RemovesTheSaga(TFixture fixture)
    {
        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenDeletingTheLoadedSaga())
            .And(_ => fixture.AndFindingTheSaga())
            .Then(_ => fixture.ThenNothingShouldBeFound())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void DeleteAsync_WithAStaleVersion_ThrowsAConflictAndKeepsTheSaga(TFixture fixture)
    {
        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenAnotherMessageUpdatesItFirstTo("""{"Step":2}"""))
            .And(_ => fixture.AndDeletingTheSagaLoadedEarlier())
            .Then(_ => fixture.ThenItShouldFailWithAConflict())
            .And(_ => fixture.ThenTheStoredStateShouldStillBe("""{"Step":2}"""))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void FindAsync_ForAnotherSagaNameWithTheSameKey_FindsNothing(TFixture fixture)
    {
        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenFindingAnotherSagaWithTheSameKey())
            .Then(_ => fixture.ThenNothingShouldBeFound())
            .BDDfy();
    }
}

public class InMemorySagaStateStoreTests : SagaStateStoreContractTests<InMemorySagaStateStoreFixture>
{
}
