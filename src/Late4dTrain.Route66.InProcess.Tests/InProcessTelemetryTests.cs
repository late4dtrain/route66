using AutoFixture.Xunit2;
using Late4dTrain.Route66.InProcess.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.InProcess.Tests;

public class InProcessTelemetryTests
{
    [Theory]
    [AutoData]
    public void Handling_IsTracedAsHandleSpansUnderTheSendersSpan(InProcessTelemetryFixture fixture)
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
    public void Handling_ThatThrows_IsRecordedAsAnErrorOnTheSpanAndTheMetric(InProcessTelemetryFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationWithHandlersAndMetrics())
            .When(_ => fixture.WhenACommandWhoseHandlerThrowsIsSentWithinATrace())
            .Then(_ => fixture.ThenTheHandleSpanShouldRecordTheFailure())
            .And(_ => fixture.ThenTheHandlerDurationShouldCarryTheErrorType())
            .BDDfy();
    }
}
