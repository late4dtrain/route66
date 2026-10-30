using AutoFixture.Xunit2;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class LogEventTests
{
    [Theory]
    [AutoData]
    public void LogEvents_HaveUniqueIdsInTheirPackagesRange(LogEventFixture fixture)
    {
        this.Given(_ => fixture.GivenTheLogEventsOfEveryRoute66Package())
            .Then(_ => fixture.ThenEveryPackageShouldHaveLogEvents())
            .And(_ => fixture.ThenNoTwoEventsShouldShareAnId())
            .And(_ => fixture.ThenEveryEventIdShouldBeInItsPackagesRange())
            .And(_ => fixture.ThenNoTwoEventsInAPackageShouldShareAName())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void LogEvents_AreExactlyTheOnesTheReadmeLists(LogEventFixture fixture)
    {
        this.Given(_ => fixture.GivenTheLogEventsOfEveryRoute66Package())
            .And(_ => fixture.GivenTheReadme())
            .Then(_ => fixture.ThenTheReadmeShouldListExactlyTheseEvents())
            .BDDfy();
    }
}
