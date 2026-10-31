using AutoFixture.Xunit2;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class ReceivedMessageProcessorTests
{
    [Theory]
    [AutoData]
    public void ProcessAsync_ForAKnownCommand_RunsItsHandlerWithTheIdsItArrivedWith(ReceivedMessageProcessorFixture fixture)
    {
        this.Given(_ => fixture.GivenAProcessorThatReceivesPlaceOrderAndOrderPlaced())
            .When(_ => fixture.WhenProcessingAPlaceOrderCloudEvent("application/json"))
            .Then(_ => fixture.ThenItShouldBeHandled())
            .And(_ => fixture.ThenThePlaceOrderHandlerShouldHaveRunWithTheIdsItArrivedWith())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ProcessAsync_WhenTheContentTypeHasParameters_StillReadsIt(ReceivedMessageProcessorFixture fixture)
    {
        this.Given(_ => fixture.GivenAProcessorThatReceivesPlaceOrderAndOrderPlaced())
            .When(_ => fixture.WhenProcessingAPlaceOrderCloudEvent("application/json; charset=utf-8"))
            .Then(_ => fixture.ThenItShouldBeHandled())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ProcessAsync_ForAKnownEvent_RunsEveryHandler(ReceivedMessageProcessorFixture fixture)
    {
        this.Given(_ => fixture.GivenAProcessorThatReceivesPlaceOrderAndOrderPlaced())
            .When(_ => fixture.WhenProcessingAnOrderPlacedCloudEvent())
            .Then(_ => fixture.ThenItShouldBeHandled())
            .And(_ => fixture.ThenBothOrderPlacedHandlersShouldHaveRun())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ProcessAsync_WhenTheTypeIsNotReceivedHere_RejectsIt(ReceivedMessageProcessorFixture fixture)
    {
        this.Given(_ => fixture.GivenAProcessorThatReceivesPlaceOrderAndOrderPlaced())
            .When(_ => fixture.WhenProcessingACloudEventOfAnUnknownType())
            .Then(_ => fixture.ThenItShouldBeRejectedBecause("No message type is received here under the name \"com.late4dtrain.unknown\"."))
            .And(_ => fixture.ThenNoHandlerShouldHaveRun())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ProcessAsync_WhenTheContentTypeIsDifferent_RejectsIt(ReceivedMessageProcessorFixture fixture)
    {
        this.Given(_ => fixture.GivenAProcessorThatReceivesPlaceOrderAndOrderPlaced())
            .When(_ => fixture.WhenProcessingAPlaceOrderCloudEvent("application/xml"))
            .Then(_ => fixture.ThenItShouldBeRejectedBecause("The content type \"application/xml\" can't be read here; expected \"application/json\"."))
            .And(_ => fixture.ThenNoHandlerShouldHaveRun())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ProcessAsync_WhenTheDataCantBeRead_RejectsIt(ReceivedMessageProcessorFixture fixture)
    {
        this.Given(_ => fixture.GivenAProcessorThatReceivesPlaceOrderAndOrderPlaced())
            .When(_ => fixture.WhenProcessingAPlaceOrderCloudEventWithBrokenData())
            .Then(_ => fixture.ThenItShouldBeRejectedBecauseItsDataCantBeRead())
            .And(_ => fixture.ThenNoHandlerShouldHaveRun())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ProcessAsync_WhenAHandlerThrows_LetsTheExceptionThroughForRedelivery(ReceivedMessageProcessorFixture fixture)
    {
        this.Given(_ => fixture.GivenAProcessorThatReceivesPlaceOrderAndOrderPlaced())
            .When(_ => fixture.WhenProcessingAPlaceOrderThatItsHandlerRefuses())
            .Then(_ => fixture.ThenProcessingShouldThrowTheHandlersException())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ProcessAsync_WhenAHandlerThrowsDeadLetterMessageException_RejectsTheMessageWithoutRetry(ReceivedMessageProcessorFixture fixture)
    {
        this.Given(_ => fixture.GivenAProcessorThatReceivesPlaceOrderAndOrderPlaced())
            .When(_ => fixture.WhenProcessingAPlaceOrderThatItsHandlerPermanentlyRejects())
            .Then(_ => fixture.ThenItShouldBeRejectedBecause("This order can no longer be accepted."))
            .BDDfy();
    }
}
