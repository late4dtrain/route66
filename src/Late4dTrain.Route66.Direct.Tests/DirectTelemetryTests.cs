using AutoFixture.Xunit2;
using Late4dTrain.Route66.Direct.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Direct.Tests;

public class DirectTelemetryTests
{
    [Theory]
    [AutoData]
    public void Handling_IsTracedAsHandleSpansUnderTheSendersSpan(DirectTelemetryFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationWithHandlersAndMetrics())
            .When(_ => fixture.WhenMakeDinnerIsSentWithinATrace())
            .Then(_ => fixture.ThenTheCommandsHandleSpanShouldBeAChildOfTheSendersSpan())
            .And(_ => fixture.ThenTheEventsHandleSpanShouldBeAChildOfTheCommandsHandleSpan())
            .And(_ => fixture.ThenTheHandlerDurationShouldBeRecordedForEachMessage())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Handling_ThatThrows_IsRecordedAsAnErrorOnTheSpanAndTheMetric(DirectTelemetryFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationWithHandlersAndMetrics())
            .When(_ => fixture.WhenACommandWhoseHandlerThrowsIsSentWithinATrace())
            .Then(_ => fixture.ThenTheHandleSpanShouldRecordTheFailure())
            .And(_ => fixture.ThenTheHandlerDurationShouldCarryTheErrorType())
            .BDDfy();
    }
}
