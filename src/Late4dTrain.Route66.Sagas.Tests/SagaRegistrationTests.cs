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
    public void ContinuesWith_WhenTheSagaDoesNotHandleTheMessage_Throws(SagaRegistrationFixture fixture)
    {
        this.When(_ => fixture.WhenMappingAMessageTheSagaHasNoStepFor())
            .Then(_ => fixture.ThenRegistrationShouldFailWith("*TableSaga maps *DinnerServed with Continue, but doesn't implement IContinueSagaHandler<TableState, DinnerServed>."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Add_WhenTheSagaHasNoStartingMessage_Throws(SagaRegistrationFixture fixture)
    {
        this.When(_ => fixture.WhenRegisteringASagaThatOnlyContinues())
            .Then(_ => fixture.ThenRegistrationShouldFailWith("*ContinueOnlySaga has no message it StartsWith, so it could never begin."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ContinuesWith_WhenTheSagaImplementsTheWrongLifecycleRole_Throws(SagaRegistrationFixture fixture)
    {
        this.When(_ => fixture.WhenMappingAStartingHandlerAsAContinuation())
            .Then(_ => fixture.ThenRegistrationShouldFailWith("*SeatingSaga maps *SeatGuest with Continue, but implements IStartSagaHandler<TableState, SeatGuest>; implement IContinueSagaHandler<TableState, SeatGuest>."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ContinuesWith_WhenTheMessageIsAlreadyMapped_Throws(SagaRegistrationFixture fixture)
    {
        this.When(_ => fixture.WhenMappingTheSameMessageTwice())
            .Then(_ => fixture.ThenRegistrationShouldFailWith("*TableSaga already maps *GuestSeated. Each message type maps to a saga once, with StartsWith, ContinuesWith, EndsWith or CancelsWith."))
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
