using AutoFixture.Xunit2;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaLoggingTests
{
    [Theory]
    [AutoData]
    public void Saga_ThatStartsAndFinishesInOneStep_LogsBothAtDebug(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSaga())
            .When(_ => fixture.WhenAFreeOrderIsPlaced())
            .Then(_ => fixture.ThenTheSagaShouldLogThatItStartedAndFinished())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Saga_WhenCancelled_LogsCancellationInsteadOfSuccessfulCompletion(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSaga())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(42m))
            .And(_ => fixture.AndThePaymentDeadlinePasses())
            .Then(_ => fixture.ThenTheSagaShouldLogThatItStartedAndWasCancelled())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Saga_GivenTheSameEventTwice_LogsTheSecondAsAlreadyHandled(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSaga())
            .When(_ => fixture.WhenOrderPlacedIsDeliveredTwice())
            .Then(_ => fixture.ThenTheSecondDeliveryShouldBeLoggedAsAlreadyHandled("order-placed-delivery"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Saga_GivenTheSameCommandTwice_LogsTheSecondAsAlreadyHandled(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSaga())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(42m))
            .And(_ => fixture.AndCancelOrderIsDeliveredTwice())
            .Then(_ => fixture.ThenTheSecondDeliveryShouldBeLoggedAsAlreadyHandled("cancel-order-delivery"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Saga_GivenAMessageForASagaThatIsntRunning_LogsThatItIgnoredIt(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSaga())
            .When(_ => fixture.WhenPaymentIsReceivedForAnOrderThatWasNeverPlaced())
            .Then(_ => fixture.ThenTheIgnoredPaymentShouldBeLoggedAsNoSagaRunning())
            .BDDfy();
    }
}
