using AutoFixture.Xunit2;
using Late4dTrain.Route66.InProcess.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.InProcess.Tests;

public class InProcessConfigurationTests
{
    [Theory]
    [AutoData]
    public void UseInProcess_WithMessageTypesFromConfiguration_DispatchesThemInProcess(InProcessConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationWhoseInProcessMessagesAreConfigured())
            .When(_ => fixture.WhenMakeDinnerIsSent())
            .Then(_ => fixture.ThenItsHandlerShouldHaveRun())
            .BDDfy();
    }
}
