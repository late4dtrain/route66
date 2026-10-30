using AutoFixture.Xunit2;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaMetricsTests
{
    [Theory]
    [AutoData]
    public void Saga_GivenTheSameMessageTwice_CountsItAsSkippedAsAlreadyHandled(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSaga())
            .When(_ => fixture.WhenOrderPlacedIsDeliveredTwice())
            .Then(_ => fixture.ThenOneSkippedMessageShouldBeCounted("already_handled"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Saga_GivenAMessageForASagaThatIsntRunning_CountsItAsSkippedAsNotRunning(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSaga())
            .When(_ => fixture.WhenPaymentIsReceivedForAnOrderThatWasNeverPlaced())
            .Then(_ => fixture.ThenOneSkippedMessageShouldBeCounted("not_running"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Saga_WhenAnotherMessageSavesFirst_CountsTheConflict(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSagaWithAStoreWhereAnotherMessageWinsTheFirstSave())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(42m))
            .And(_ => fixture.AndTheOrderIsCancelled())
            .Then(_ => fixture.ThenOneConflictShouldBeCounted())
            .BDDfy();
    }
}
