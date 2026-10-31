using AutoFixture.Xunit2;
using Late4dTrain.Route66.Direct.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Direct.Tests;

public class DirectConfigurationTests
{
    [Theory]
    [AutoData]
    public void UseDirect_WithMessageTypesFromConfiguration_DispatchesThemDirect(DirectConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationWhoseDirectMessagesAreConfigured())
            .When(_ => fixture.WhenMakeDinnerIsSent())
            .Then(_ => fixture.ThenItsHandlerShouldHaveRun())
            .BDDfy();
    }
}
