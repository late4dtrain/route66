using AutoFixture.Xunit2;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class PendingQueriesTests
{
    [Theory]
    [AutoData]
    public void Answer_ToAWaitingQuery_IsReadAsItsResult(PendingQueriesFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueryWaitingForItsAnswer())
            .When(_ => fixture.WhenItsAnswerArrives())
            .Then(_ => fixture.ThenTheResultShouldBeTheDinner())
            .And(_ => fixture.ThenNoQueryShouldBeWaiting())
            .And(_ => fixture.ThenTheQueryDurationShouldBeRecordedWithoutAnError())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Answer_ThatArrivesBeforeTheQueryStartsWaiting_IsStillRead(PendingQueriesFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueryWaitingForItsAnswer())
            .And(_ => fixture.GivenItsAnswerHasAlreadyArrived())
            .When(_ => fixture.WhenReadingTheAnswer())
            .Then(_ => fixture.ThenTheResultShouldBeTheDinner())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Dispose_AfterAnAnswerFreedTheId_DoesNotRemoveTheNextWaiter(PendingQueriesFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueryWaitingForItsAnswer())
            .And(_ => fixture.GivenItsAnswerHasAlreadyArrived())
            .And(_ => fixture.GivenAnotherQueryReusesTheId())
            .When(_ => fixture.WhenDisposingTheFirstWaiter())
            .Then(_ => fixture.ThenTheSecondQueryShouldReceiveItsOwnAnswer())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ReadAsync_AfterAnAnswerFreedTheId_DoesNotRemoveTheNextWaiter(PendingQueriesFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueryWaitingForItsAnswer())
            .And(_ => fixture.GivenItsAnswerHasAlreadyArrived())
            .And(_ => fixture.GivenAnotherQueryReusesTheId())
            .When(_ => fixture.WhenReadingTheAnswer())
            .Then(_ => fixture.ThenTheResultShouldBeTheDinner())
            .And(_ => fixture.ThenTheSecondQueryShouldReceiveItsOwnAnswer())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ReadAsync_CancelledAfterDisposalAndIdReuse_DoesNotRemoveTheNextWaiter(PendingQueriesFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueryWaitingForItsAnswer())
            .When(_ => fixture.WhenTheCallerCancelsAfterDisposalAndIdReuse())
            .Then(_ => fixture.ThenReadingShouldThrowOperationCanceledException())
            .And(_ => fixture.ThenTheSecondQueryShouldReceiveItsOwnAnswer())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Answer_WithNoData_IsReadAsNull(PendingQueriesFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueryWaitingForItsAnswer())
            .When(_ => fixture.WhenAnAnswerWithNoDataArrives())
            .Then(_ => fixture.ThenTheResultShouldBeNull())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void FailedAnswer_ThrowsQueryFailedException(PendingQueriesFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueryWaitingForItsAnswer())
            .When(_ => fixture.WhenAFailedAnswerArrives())
            .Then(_ => fixture.ThenReadingShouldThrowQueryFailedExceptionWithTheFailure())
            .And(_ => fixture.ThenTheQueryDurationShouldBeRecordedWithTheError(typeof(Late4dTrain.Route66.Querying.QueryFailedException).FullName!))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Answer_OfAnotherType_ThrowsQueryFailedException(PendingQueriesFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueryWaitingForItsAnswer())
            .When(_ => fixture.WhenAnAnswerOfAnotherTypeArrives())
            .Then(_ => fixture.ThenReadingShouldThrowQueryFailedExceptionBecauseOfTheType())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Query_WithoutAnAnswerInTime_ThrowsQueryTimeoutExceptionAndStopsWaiting(PendingQueriesFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueryWaitingForItsAnswer())
            .When(_ => fixture.WhenNoAnswerArrivesInTime())
            .Then(_ => fixture.ThenReadingShouldThrowQueryTimeoutException())
            .And(_ => fixture.ThenNoQueryShouldBeWaiting())
            .And(_ => fixture.ThenTheQueryDurationShouldBeRecordedWithTheError(typeof(Late4dTrain.Route66.Querying.QueryTimeoutException).FullName!))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Query_CancelledWhileWaiting_ThrowsOperationCanceledException(PendingQueriesFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueryWaitingForItsAnswer())
            .When(_ => fixture.WhenTheCallerCancelsWhileWaiting())
            .Then(_ => fixture.ThenReadingShouldThrowOperationCanceledException())
            .And(_ => fixture.ThenNoQueryShouldBeWaiting())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Answer_ThatNoQueryIsWaitingFor_IsIgnoredAndLogged(PendingQueriesFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueryThatHasStoppedWaiting())
            .When(_ => fixture.WhenItsAnswerArrivesLate())
            .Then(_ => fixture.ThenTheAnswerShouldBeIgnoredAndLogged())
            .BDDfy();
    }
}
