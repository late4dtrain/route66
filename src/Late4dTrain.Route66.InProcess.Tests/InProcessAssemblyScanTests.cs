using AutoFixture.Xunit2;
using Late4dTrain.Route66.InProcess.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.InProcess.Tests;

public class InProcessAssemblyScanTests
{
    [Theory]
    [AutoData]
    public void RegisterHandlersFromAssembly_WhenAssemblyHasHandlers_RoutesTheMessagesTheyHandle(InProcessAssemblyScanFixture fixture)
    {
        this.Given(_ => fixture.GivenTheScannedAssemblyIsRegisteredForInProcess())
            .When(_ => fixture.WhenDispatchingEachLocalMessage())
            .Then(_ => fixture.ThenEachLocalMessageShouldReachItsHandler())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void RegisterHandlersFromAssembly_WhenAMessageHasNoHandlerInTheAssembly_LeavesItForAnotherTransport(InProcessAssemblyScanFixture fixture)
    {
        this.Given(_ => fixture.GivenTheScannedAssemblyIsRegisteredAlongsideAnotherTransportForTheRemoteMessages())
            .When(_ => fixture.WhenDispatchingEachRemoteMessage())
            .Then(_ => fixture.ThenEachRemoteMessageShouldReachTheOtherTransport())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void RegisterHandlersFromAssembly_WhenAScannedHandlerIsNotInTheContainer_ThrowsNoHandlerRegistered(InProcessAssemblyScanFixture fixture)
    {
        this.Given(_ => fixture.GivenTheLocalCommandHandlerIsMissingFromTheContainer())
            .When(_ => fixture.WhenConfiguringInProcessWithTheScannedAssembly())
            .Then(_ => fixture.ThenConfigurationShouldFailWithNoCommandHandlerError())
            .BDDfy();
    }
}
