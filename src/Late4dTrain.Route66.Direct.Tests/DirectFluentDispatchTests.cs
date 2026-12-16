using AutoFixture.Xunit2;
using Late4dTrain.Route66.Direct.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Direct.Tests;

public class DirectFluentDispatchTests
{
    [Theory]
    [AutoData]
    public void Receive_RegistersTransientHandlerAndDeclaresItsDirectRoute(DirectFluentDispatchFixture fixture)
    {
        this.Given(_ => fixture.GivenPingIsReceivedWithItsHandler())
            .When(_ => fixture.WhenSendingPing())
            .Then(_ => fixture.ThenPingHasATransientHandler())
            .And(_ => fixture.ThenPingWasHandledOnce())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ReceiveAndSend_KeepOneDirectRouteForTheSameMessageKind(DirectFluentDispatchFixture fixture)
    {
        this.Given(_ => fixture.GivenPingIsBothReceivedAndSent())
            .When(_ => fixture.WhenRegisteringDirectRoutes())
            .Then(_ => fixture.ThenPingHasOneHandler())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_RegistersTransientHandlerAndResolvesScopedDependenciesPerDispatch(DirectFluentDispatchFixture fixture)
    {
        this.Given(_ => fixture.GivenPingIsBothReceivedAndSent())
            .When(_ => fixture.WhenSendingPingTwice())
            .Then(_ => fixture.ThenPingHasATransientHandler())
            .And(_ => fixture.AndEachDispatchUsedADifferentScope())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void QueryAndPublish_RegisterQueryAndAllEventHandlers(DirectFluentDispatchFixture fixture)
    {
        this.Given(_ => fixture.GivenACountQueryAndTwoPongSubscribers())
            .When(_ => fixture.WhenQueryingThenPublishing())
            .Then(_ => fixture.ThenTheCountIsSeven())
            .And(_ => fixture.AndSubscribersRanInOrder())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Publish_RepeatedHandlerPairKeepsExistingLifetimeAndDoesNotDuplicateEvent(DirectFluentDispatchFixture fixture)
    {
        this.Given(_ => fixture.GivenAScopedPongHandler())
            .When(_ => fixture.WhenRegisteringThatSubscriberTwice())
            .Then(_ => fixture.ThenTheSingleSubscriberRemainsScoped())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Send_DistinctCommandHandlersStillFailTheExactlyOneCheck(DirectFluentDispatchFixture fixture)
    {
        this.Given(_ => fixture.GivenTwoDifferentPingHandlers())
            .When(_ => fixture.WhenAttemptingRegistration())
            .Then(_ => fixture.ThenRegistrationFailsWith("Multiple command handlers"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Send_UsesExistingHandlerWithoutWithHandler(DirectFluentDispatchFixture fixture)
    {
        this.Given(_ => fixture.GivenPingHasAnExistingHandler())
            .When(_ => fixture.WhenSendingPing())
            .Then(_ => fixture.ThenPingWasHandledOnce())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Query_InvalidHandlerFailsAtRegistration(DirectFluentDispatchFixture fixture)
    {
        this.Given(_ => fixture.GivenACommandHandlerForTheQuery())
            .When(_ => fixture.WhenAttemptingRegistration())
            .Then(_ => fixture.ThenRegistrationFailsWith("IQueryHandler"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Query_NonQueryTypeFailsAtRegistration(DirectFluentDispatchFixture fixture)
    {
        this.Given(_ => fixture.GivenPingIsDeclaredAsAQuery())
            .When(_ => fixture.WhenAttemptingRegistration())
            .Then(_ => fixture.ThenRegistrationFailsWith("has to be a query"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SendAndPublish_SelectTheirMatchingRoutesForAMessageWithBothKinds(DirectFluentDispatchFixture fixture)
    {
        this.Given(_ => fixture.GivenAnEventHandlerForADualRoleMessage())
            .When(_ => fixture.WhenRegisteringItsCommandAndEventRoutes())
            .Then(_ => fixture.ThenBothRolesKeepTheirHandlers())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Send_KeyedRegistrationDoesNotHideTheAutomaticHandler(DirectFluentDispatchFixture fixture)
    {
        this.Given(_ => fixture.GivenAKeyedPingHandler())
            .And(_ => fixture.GivenPingIsReceivedWithItsHandler())
            .When(_ => fixture.WhenSendingPing())
            .Then(_ => fixture.ThenPingWasHandledOnce())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Send_KeyedHandlerAloneCannotHandleUnkeyedDispatch(DirectFluentDispatchFixture fixture)
    {
        this.Given(_ => fixture.GivenOnlyAKeyedHandlerForSend())
            .When(_ => fixture.WhenAttemptingRegistration())
            .Then(_ => fixture.ThenRegistrationFailsWith("No command handler"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AddRoute66_NestedCallDoesNotValidateOuterHandlersBeforeTheyAreRegistered(DirectFluentDispatchFixture fixture)
    {
        this.Given(_ => fixture.GivenNestedRegistrationsForAllThreeRoutes())
            .When(_ => fixture.WhenSendingPublishingAndQuerying())
            .Then(_ => fixture.ThenTheCountIsSeven())
            .And(_ => fixture.ThenPingWasHandledOnce())
            .And(_ => fixture.AndTheNestedSubscriberRanOnce())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AddRoute66_RechecksAnEarlierCommandWhenAnotherHandlerIsAdded(DirectFluentDispatchFixture fixture)
    {
        this.Given(_ => fixture.GivenAnEarlierPingRoute())
            .And(_ => fixture.AndAnotherPingHandlerIsAdded())
            .When(_ => fixture.WhenRegisteringFromConfiguration())
            .Then(_ => fixture.ThenRegistrationFailsWith("Multiple command handlers"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AddRoute66_RechecksAnEarlierQueryWhenAnotherHandlerIsAdded(DirectFluentDispatchFixture fixture)
    {
        this.Given(_ => fixture.GivenAnEarlierQueryFromConfiguration())
            .When(_ => fixture.WhenRegisteringASecondQueryHandler())
            .Then(_ => fixture.ThenRegistrationFailsWith("Multiple query handlers"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AddRoute66_RechecksAnEarlierQueryWhenOnlyAKeyedHandlerRemains(DirectFluentDispatchFixture fixture)
    {
        this.Given(_ => fixture.GivenAnEarlierQuery())
            .And(_ => fixture.AndOnlyAKeyedQueryHandlerRemains())
            .When(_ => fixture.WhenRegisteringAgain())
            .Then(_ => fixture.ThenRegistrationFailsWith("No query handler"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AddRoute66_RunsCustomChecksOncePerRegistration(DirectFluentDispatchFixture fixture)
    {
        this.Given(_ => fixture.GivenAPingRouteWithACustomCheck())
            .When(_ => fixture.WhenAddingAPongRoute())
            .Then(_ => fixture.ThenTheCustomCheckRanOnce())
            .BDDfy();
    }
}
