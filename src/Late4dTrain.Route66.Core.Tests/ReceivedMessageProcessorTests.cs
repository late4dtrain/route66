using AutoFixture.Xunit2;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class ReceivedMessageProcessorTests
{
    [Theory]
    [AutoData]
    public void ProcessAsync_WhenARejectionCannotBeSerialized_StillRejectsTheQuery(ReceivedMessageProcessorFixture fixture)
    {
        this.Given(_ => fixture.GivenASerializerUnableToWriteARejection())
            .When(_ => fixture.WhenProcessingAPermanentlyRejectedQuery())
            .Then(_ => fixture.ThenItShouldBeRejectedBecause("Missing order ID."))
            .And(_ => fixture.ThenNoReplyShouldBeAttached())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ProcessAsync_WhenAnUnknownTypeCannotBeAnswered_PreservesTheRejection(ReceivedMessageProcessorFixture fixture)
    {
        this.Given(_ => fixture.GivenASerializerUnableToWriteARejection())
            .When(_ => fixture.WhenProcessingACloudEventOfAnUnknownType())
            .Then(_ => fixture.ThenItShouldBeRejectedBecause("No message type is received here under the name \"com.late4dtrain.unknown\"."))
            .And(_ => fixture.ThenNoReplyShouldBeAttached())
            .BDDfy();
    }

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
    public void ProcessAsync_DerivedEvent_RunsBothHandlersForTheMappedContract(ReceivedMessageProcessorFixture fixture)
    {
        this.Given(_ => fixture.GivenAProcessorThatReceivesPlaceOrderAndOrderPlaced())
            .When(_ => fixture.WhenProcessingAnOnlineOrder("placed"))
            .Then(_ => fixture.ThenItShouldBeHandled())
            .And(_ => fixture.ThenBothSubscribersShouldReceiveTheOnlineOrder())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ProcessAsync_DerivedCommand_RunsTheHandlerForTheMappedContract(ReceivedMessageProcessorFixture fixture)
    {
        this.Given(_ => fixture.GivenAProcessorThatReceivesPlaceOrderAndOrderPlaced())
            .When(_ => fixture.WhenProcessingAnOnlineOrder("place"))
            .Then(_ => fixture.ThenItShouldBeHandled())
            .And(_ => fixture.ThenTheCommandHandlerShouldReceiveTheOnlineOrder())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ProcessAsync_DerivedQuery_AnswersUsingTheMappedContract(ReceivedMessageProcessorFixture fixture)
    {
        this.Given(_ => fixture.GivenAProcessorThatReceivesPlaceOrderAndOrderPlaced())
            .When(_ => fixture.WhenProcessingAnOnlineOrder("get"))
            .Then(_ => fixture.ThenItShouldBeHandled())
            .And(_ => fixture.ThenTheQueryShouldReturnTheOnlineOrderId())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ProcessAsync_EventMappedWithoutSubscribers_IsStillHandled(ReceivedMessageProcessorFixture fixture)
    {
        this.Given(_ => fixture.GivenAProcessorThatReceivesPlaceOrderAndOrderPlaced())
            .When(_ => fixture.WhenProcessingAnEventWithNoSubscribers())
            .Then(_ => fixture.ThenItShouldBeHandled())
            .And(_ => fixture.ThenNoHandlerShouldHaveRun())
            .BDDfy();
    }

    [Theory]
    [InlineData("place", false)]
    [InlineData("place", true)]
    [InlineData("placed", false)]
    [InlineData("placed", true)]
    [InlineData("get", false)]
    [InlineData("get", true)]
    public void ProcessAsync_InvalidSerializerResult_IsRejectedBeforeDispatch(string operation, bool returnsNull)
    {
        var fixture = new ReceivedMessageProcessorFixture();
        this.Given(_ => fixture.GivenASerializerReturningInvalidData(returnsNull))
            .When(_ => fixture.WhenProcessingAnOnlineOrder(operation))
            .Then(_ => fixture.ThenItShouldBeRejectedWithoutRememberingIt(operation))
            .And(_ => fixture.ThenNoHandlerShouldHaveRun())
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
