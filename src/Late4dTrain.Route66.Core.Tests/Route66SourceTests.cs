using AutoFixture.Xunit2;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class Route66SourceTests
{
    [Theory]
    [AutoData]
    public void AddRoute66_WhenASourceIsSet_SendsMessagesFromIt(Route66SourceFixture fixture)
    {
        this.Given(_ => fixture.GivenRoute66IsConfiguredWithASource())
            .When(_ => fixture.WhenResolvingTheEnvelopeFactory())
            .Then(_ => fixture.ThenTheSourceShouldBe("https://late4dtrain.com/dinners"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AddRoute66_WhenNoSourceIsSet_UsesTheEntryAssemblyName(Route66SourceFixture fixture)
    {
        this.Given(_ => fixture.GivenRoute66IsConfiguredWithoutASource())
            .When(_ => fixture.WhenResolvingTheEnvelopeFactory())
            .Then(_ => fixture.ThenTheSourceShouldBeTheEntryAssemblyName())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AddRoute66_WhenTheSourceIsSetInAnEarlierCall_KeepsIt(Route66SourceFixture fixture)
    {
        this.Given(_ => fixture.GivenTheSourceIsSetInTheFirstOfTwoAddRoute66Calls())
            .When(_ => fixture.WhenResolvingTheEnvelopeFactory())
            .Then(_ => fixture.ThenTheSourceShouldBe("https://late4dtrain.com/dinners"))
            .BDDfy();
    }
}
