using AutoFixture.Xunit2;
using Late4dTrain.Route66.InProcess.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.InProcess.Tests;

public class InProcessQueryRegistrationTests
{
    [Theory]
    [AutoData]
    public void QueryAsync_WhenQueryIsRegistered_ResolvesHandlerReturnsResultAndPassesQueryInstance(InProcessQueryRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenGetDinnerHandlerIsRegisteredForInProcess())
            .When(_ => fixture.WhenQueryingDinner())
            .Then(_ => fixture.ThenQueryResultAndInvokedHandlerShouldMatchExpectedData())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void QueryAsync_WhenQueryIsNotRegistered_ThrowsRouteNotFound(InProcessQueryRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenOnlyGetDinnerIsRegisteredForInProcess())
            .When(_ => fixture.WhenQueryingDinnerStatus())
            .Then(_ => fixture.ThenQueryShouldFailWithRouteNotFound())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void QueryAsync_WhenHandlerReturnsNull_ReturnsNull(InProcessQueryRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenFindDinnerHandlerFindsNoDinnerForInProcess())
            .When(_ => fixture.WhenFindingDinner())
            .Then(_ => fixture.ThenTheQueryShouldReturnNoDinner())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void RegisterHandlersFor_WhenMultipleQueryHandlersAreRegistered_ThrowsExactlyOneRequired(InProcessQueryRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenMultipleGetDinnerHandlersAreRegisteredForInProcess())
            .When(_ => fixture.WhenConfiguringInProcessWithDuplicateQueryHandlers())
            .Then(_ => fixture.ThenConfigurationShouldFailWithMultipleQueryHandlerError())
            .BDDfy();
    }
}
