using AutoFixture.Xunit2;
using Late4dTrain.Route66.Direct.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Direct.Tests;

public class DirectQueryRegistrationTests
{
    [Theory]
    [AutoData]
    public void QueryAsync_WhenQueryIsRegistered_ResolvesHandlerReturnsResultAndPassesQueryInstance(DirectQueryRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenGetDinnerHandlerIsRegisteredForDirect())
            .When(_ => fixture.WhenQueryingDinner())
            .Then(_ => fixture.ThenQueryResultAndInvokedHandlerShouldMatchExpectedData())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void QueryAsync_WhenQueryIsNotRegistered_ThrowsRouteNotFound(DirectQueryRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenOnlyGetDinnerIsRegisteredForDirect())
            .When(_ => fixture.WhenQueryingDinnerStatus())
            .Then(_ => fixture.ThenQueryShouldFailWithRouteNotFound())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void QueryAsync_WhenHandlerReturnsNull_ReturnsNull(DirectQueryRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenFindDinnerHandlerFindsNoDinnerForDirect())
            .When(_ => fixture.WhenFindingDinner())
            .Then(_ => fixture.ThenTheQueryShouldReturnNoDinner())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_WhenMultipleQueryHandlersAreRegistered_ThrowsExactlyOneRequired(DirectQueryRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenMultipleGetDinnerHandlersAreRegisteredForDirect())
            .When(_ => fixture.WhenConfiguringDirectWithDuplicateQueryHandlers())
            .Then(_ => fixture.ThenConfigurationShouldFailWithMultipleQueryHandlerError())
            .BDDfy();
    }
}
