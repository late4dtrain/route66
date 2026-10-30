using AutoFixture.Xunit2;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaRegistrationTests
{
    [Theory]
    [AutoData]
    public void UseSagas_WithoutAStore_Throws(SagaRegistrationFixture fixture)
    {
        this.When(_ => fixture.WhenRegisteringASagaWithoutAStore())
            .Then(_ => fixture.ThenRegistrationShouldFailWith("Sagas need somewhere to keep their state: call UseInMemoryStore(), or a durable store's Use… method, inside UseSagas."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void StartsWith_WhenTheSagaDoesNotHandleTheMessage_Throws(SagaRegistrationFixture fixture)
    {
        this.When(_ => fixture.WhenMappingAMessageTheSagaHasNoStepFor())
            .Then(_ => fixture.ThenRegistrationShouldFailWith("*TableSaga maps *DinnerServed but doesn't implement ISagaHandler<TableState, DinnerServed>."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Add_WhenTheSagaHasNoStartingMessage_Throws(SagaRegistrationFixture fixture)
    {
        this.When(_ => fixture.WhenRegisteringASagaThatOnlyContinues())
            .Then(_ => fixture.ThenRegistrationShouldFailWith("*TableSaga has no message it StartsWith, so it could never begin."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ContinuesWith_WhenTheMessageIsAlreadyMapped_Throws(SagaRegistrationFixture fixture)
    {
        this.When(_ => fixture.WhenMappingTheSameMessageTwice())
            .Then(_ => fixture.ThenRegistrationShouldFailWith("*TableSaga already maps *GuestSeated. Each message type maps to a saga once, with StartsWith or ContinuesWith."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void StartsWith_ACommandThatAlsoHasAnOrdinaryHandler_FailsBecauseItWouldHaveTwoHandlers(SagaRegistrationFixture fixture)
    {
        this.When(_ => fixture.WhenASagaStartsWithACommandThatAlreadyHasAHandler())
            .Then(_ => fixture.ThenRegistrationShouldFailWith("Multiple command handlers registered for command type *SeatGuest. Exactly one handler is required."))
            .BDDfy();
    }
}
