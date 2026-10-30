using AutoFixture.Xunit2;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class MetricInstrumentTests
{
    [Theory]
    [AutoData]
    public void Instruments_AreExactlyTheOnesTheReadmeLists(MetricInstrumentFixture fixture)
    {
        this.Given(_ => fixture.GivenEveryInstrumentOnRoute66sMeter())
            .And(_ => fixture.GivenTheReadme())
            .Then(_ => fixture.ThenTheReadmeShouldListExactlyTheseInstruments())
            .BDDfy();
    }
}
