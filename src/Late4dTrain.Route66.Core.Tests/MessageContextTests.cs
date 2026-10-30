using AutoFixture.Xunit2;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class MessageContextTests
{
    [Theory]
    [AutoData]
    public void SendingThroughTheContext_WhereTheScopeDidNotFlow_StillContinuesTheConversation(MessageContextFixture fixture)
    {
        this.Given(_ => fixture.GivenAHandlerContextForMakeDinner())
            .When(_ => fixture.WhenEveryRouterMethodIsCalledOnTheContextOutsideAnyScope())
            .Then(_ => fixture.ThenEachCallShouldReachTheRouterInsideMakeDinnersScope())
            .And(_ => fixture.ThenNoScopeShouldBeLeftBehind())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void QueryingThroughTheQueryContext_WhereTheScopeDidNotFlow_StillContinuesTheConversation(MessageContextFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueryContextForGetDinner())
            .When(_ => fixture.WhenAnotherQueryIsRunThroughTheQueryContextOutsideAnyScope())
            .Then(_ => fixture.ThenTheQueryShouldReachTheRouterInsideGetDinnersScope())
            .BDDfy();
    }
}
