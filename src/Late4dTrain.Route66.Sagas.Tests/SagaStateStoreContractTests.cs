using AutoFixture.Xunit2;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

// The behaviour every saga store must have. A store's test class derives from this with its own fixture; a store whose
// database isn't configured skips every test.
public abstract class SagaStateStoreContractTests<TFixture> where TFixture : SagaStateStoreContractFixture
{
    [SkippableTheory]
    [AutoData]
    public void ReadPageAsync_PreservesExclusiveProgressAndScope(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();
        this.Given(_ => fixture.GivenDeadlineRecordsAndAnUnrelatedOwner())
            .And(_ => fixture.AndPendingRecordsAcrossNames())
            .When(_ => fixture.WhenPagingAndReplacingCandidates())
            .Then(_ => fixture.ThenOnlyTheExpectedRowsWereVisited())
            .And(_ => fixture.AndTimerInspectionIncludesBusyKeysButMaintenanceDoesNot())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public async Task Deadline_QuarantineAndResumeFenceCompetingWorkers(TFixture fixture, Guid id)
    {
        fixture.SkipUnlessTheStoreIsAvailable();
        await using var scenario = fixture.DeadlineScenario(id);
        this.Given(_ => scenario.GivenTwoDeadlinesAndOneMissingMapping())
            .When(_ => scenario.WhenTheWorkerSweepsTwice())
            .Then(_ => scenario.ThenOnlyTheSecondTimerRan("mapping"))
            .And(_ => scenario.AndTwoWorkersResumeOnlyTheOriginalTimer())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void Replay_PreservesIdentityWhenThePublishingClassIsRenamed(TFixture fixture, Guid id)
    {
        fixture.SkipUnlessTheStoreIsAvailable();
        var scenario = fixture.ReplayScenario(id);
        this.Given(_ => scenario.GivenAnUndeliveredTerminalEvent())
            .When(_ => scenario.WhenThePublishingClassIsRenamed())
            .Then(_ => scenario.ThenOnlyTheSavedIdentityWasPublished())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void FindMaintenanceKeysAsync_ProtectsOrderAndExpiryAcrossWrites(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();
        this.Given(_ => fixture.GivenDeadlineRecordsAndAnUnrelatedOwner())
            .When(_ => fixture.WhenPagingDueRecords())
            .Then(_ => fixture.ThenOnlyDueRecordsAreFoundOnce())
            .And(_ => fixture.AndAConditionalUpdateRemovesTheDeadline())
            .BDDfy();
    }

    [SkippableTheory]
    [InlineAutoData("A", "a")]
    [InlineAutoData("a", "a ")]
    [InlineAutoData("é", "e\u0301")]
    [InlineAutoData("/#?%", "%2F#?%")]
    public void ExactIdentityDistinguishesSimilarNamesAndKeys(string first, string second, TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();
        this.Given(_ => fixture.GivenExactNamesAndKeys(first, second))
            .When(_ => fixture.WhenLookingForOneExactName())
            .Then(_ => fixture.ThenTheScanAndReceiptLookupFindBothExactKeys())
            .And(_ => fixture.AndEachVersionCanOnlyUpdateAndDeleteItsOwnRecord())
            .BDDfy();
    }

    [SkippableTheory]
    [InlineAutoData(false, "*")]
    [InlineAutoData(true, "*")]
    [InlineAutoData(false, "")]
    [InlineAutoData(true, "")]
    public void InvalidVersionsNeverBypassConcurrency(bool delete, string version, TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenWritingWithAnInvalidVersion(delete, version))
            .Then(_ => fixture.ThenItShouldFailWithAConflict())
            .And(_ => fixture.ThenTheStoredStateShouldStillBe("""{"Step":1}"""))
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void FindAsync_WhenNothingIsStored_ReturnsNull(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenAnEmptyStore())
            .When(_ => fixture.WhenFindingTheSaga())
            .Then(_ => fixture.ThenNothingShouldBeFound())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void InsertAsync_ThenFindAsync_ReturnsTheStateWithAVersion(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenAnEmptyStore())
            .When(_ => fixture.WhenInsertingTheSagaWith("""{"Step":1}"""))
            .And(_ => fixture.AndFindingTheSaga())
            .Then(_ => fixture.ThenTheStoredStateShouldBe("""{"Step":1}"""))
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void InsertAsync_WhenTheSagaAlreadyExists_ThrowsAConflictAndKeepsTheFirstState(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenInsertingTheSagaAgainWith("""{"Step":99}"""))
            .Then(_ => fixture.ThenItShouldFailWithAConflict())
            .And(_ => fixture.ThenTheStoredStateShouldStillBe("""{"Step":1}"""))
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void UpdateAsync_WithTheVersionThatWasLoaded_StoresTheNewStateWithANewVersion(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenUpdatingTheLoadedSagaTo("""{"Step":2}"""))
            .Then(_ => fixture.ThenTheStoredStateShouldStillBe("""{"Step":2}"""))
            .And(_ => fixture.ThenTheVersionShouldHaveChanged())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void UpdateAsync_WithAStaleVersion_ThrowsAConflictAndKeepsTheNewerState(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenAnotherMessageUpdatesItFirstTo("""{"Step":2}"""))
            .And(_ => fixture.AndUpdatingTheSagaLoadedEarlierTo("""{"Step":3}"""))
            .Then(_ => fixture.ThenItShouldFailWithAConflict())
            .And(_ => fixture.ThenTheStoredStateShouldStillBe("""{"Step":2}"""))
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void UpdateAsync_WhenTheSagaWasDeleted_ThrowsAConflict(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenAnotherMessageDeletesItFirst())
            .And(_ => fixture.AndUpdatingTheSagaLoadedEarlierTo("""{"Step":3}"""))
            .Then(_ => fixture.ThenItShouldFailWithAConflict())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void UpdateAsync_WhenTheSagaWasReplacedUnderTheSameKey_ThrowsAConflictAndKeepsTheReplacement(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenAnotherMessageReplacesTheSagaWith("""{"Step":2}"""))
            .And(_ => fixture.AndUpdatingTheSagaLoadedEarlierTo("""{"Step":3}"""))
            .Then(_ => fixture.ThenItShouldFailWithAConflict())
            .And(_ => fixture.ThenTheStoredStateShouldStillBe("""{"Step":2}"""))
            .And(_ => fixture.ThenTheReturnedVersionShouldBeTheStoredOne())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void UpdateAsync_WhenBothTheOriginalAndReplacementWereUpdatedOnce_RejectsTheOriginalVersion(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .And(_ => fixture.AndTheSagaIsUpdatedAndReloadedWith("""{"Step":2}"""))
            .When(_ => fixture.WhenAnotherMessageReplacesTheSagaWith("""{"Step":3}"""))
            .And(_ => fixture.AndUpdatingItWithTheReturnedVersion("""{"Step":4}"""))
            .And(_ => fixture.AndUpdatingTheSagaLoadedEarlierTo("""{"Step":5}"""))
            .Then(_ => fixture.ThenItShouldFailWithAConflict())
            .And(_ => fixture.ThenTheStoredStateShouldStillBe("""{"Step":4}"""))
            .And(_ => fixture.ThenTheReturnedVersionShouldBeTheStoredOne())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void DeleteAsync_WithTheVersionThatWasLoaded_RemovesTheSaga(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenDeletingTheLoadedSaga())
            .And(_ => fixture.AndFindingTheSaga())
            .Then(_ => fixture.ThenNothingShouldBeFound())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void DeleteAsync_WithAStaleVersion_ThrowsAConflictAndKeepsTheSaga(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenAnotherMessageUpdatesItFirstTo("""{"Step":2}"""))
            .And(_ => fixture.AndDeletingTheSagaLoadedEarlier())
            .Then(_ => fixture.ThenItShouldFailWithAConflict())
            .And(_ => fixture.ThenTheStoredStateShouldStillBe("""{"Step":2}"""))
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void DeleteAsync_WhenTheSagaWasAlreadyDeleted_ThrowsAConflict(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenAnotherMessageDeletesItFirst())
            .And(_ => fixture.AndDeletingTheSagaLoadedEarlier())
            .Then(_ => fixture.ThenItShouldFailWithAConflict())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void DeleteAsync_WhenTheSagaWasReplacedUnderTheSameKey_ThrowsAConflictAndKeepsTheReplacement(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenAnotherMessageReplacesTheSagaWith("""{"Step":2}"""))
            .And(_ => fixture.AndDeletingTheSagaLoadedEarlier())
            .Then(_ => fixture.ThenItShouldFailWithAConflict())
            .And(_ => fixture.ThenTheStoredStateShouldStillBe("""{"Step":2}"""))
            .And(_ => fixture.ThenTheReturnedVersionShouldBeTheStoredOne())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void InsertAsync_WithTheLongestNameAndKeyEveryStoreHolds_StoresThemWhole(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenAnEmptyStore())
            .When(_ => fixture.WhenInsertingASagaWithTheLongestNameAndKeyEveryStoreHolds())
            .Then(_ => fixture.ThenItShouldBeFoundByThatNameAndKey())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void InsertAsync_ReturnsTheVersionFindAsyncThenReports(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenAnEmptyStore())
            .When(_ => fixture.WhenInsertingTheSagaWith("""{"Step":1}"""))
            .Then(_ => fixture.ThenTheReturnedVersionShouldBeTheStoredOne())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void UpdateAsync_ReturnsTheNewVersion_WhichTheNextUpdateCanUse(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenUpdatingTheLoadedSagaTo("""{"Step":2}"""))
            .And(_ => fixture.AndUpdatingItWithTheReturnedVersion("""{"Step":3}"""))
            .Then(_ => fixture.ThenTheStoredStateShouldStillBe("""{"Step":3}"""))
            .And(_ => fixture.ThenTheReturnedVersionShouldBeTheStoredOne())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void UpdateAsync_WithStateUnsentMessagesAndHandledMessageIds_ReadsAllThreeBack(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenUpdatingTheLoadedSagaWithAllThreeParts())
            .Then(_ => fixture.ThenAllThreePartsShouldReadBack())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void InsertAsync_ForAFinishedSagaWithUnsentMessages_StoresThemWithoutState(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenAnEmptyStore())
            .When(_ => fixture.WhenInsertingAFinishedSagaWithUnsentMessages())
            .Then(_ => fixture.ThenTheStoredRecordShouldHaveNoStateAndTheUnsentMessages())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void FindWithUnsentMessagesAsync_FindsSagasWithUnsentMessagesChangedBeforeTheCutOff(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenOneSagaWithUnsentMessagesAndOneWithout())
            .When(_ => fixture.WhenLookingForUnsentMessagesChangedBeforeAMinuteFromNow())
            .Then(_ => fixture.ThenOnlyTheSagaWithUnsentMessagesShouldBeFound())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void FindWithUnsentMessagesAsync_LeavesOutSagasChangedSinceTheCutOff(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenOneSagaWithUnsentMessagesAndOneWithout())
            .When(_ => fixture.WhenLookingForUnsentMessagesChangedBeforeAnHourAgo())
            .Then(_ => fixture.ThenNeitherSagaShouldBeFound())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void FindWithUnsentMessagesAsync_FiltersByRegisteredNameBeforeTakingThePage(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenOtherSagasHaveEnoughPendingMessagesToFillThePage())
            .When(_ => fixture.WhenLookingForPendingCheckoutsAndRefunds(maxCount: 2))
            .Then(_ => fixture.ThenOnlyThePendingCheckoutAndRefundShouldBeFound())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void FindWithUnsentMessagesAsync_LimitsTheNumberOfMatchingSagas(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenOtherSagasHaveEnoughPendingMessagesToFillThePage())
            .When(_ => fixture.WhenLookingForPendingCheckoutsAndRefunds(maxCount: 1))
            .Then(_ => fixture.ThenOnePendingCheckoutOrRefundShouldBeFound())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void FindWithUnsentMessagesAsync_FindsRegisteredNamesBeyondProviderParameterLimits(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenOtherSagasHaveEnoughPendingMessagesToFillThePage())
            .When(_ => fixture.WhenLookingForPendingMessagesWithManyRegisteredNames())
            .Then(_ => fixture.ThenOnlyThePendingCheckoutAndRefundShouldBeFound())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void FindWithUnsentMessagesAsync_WithNoRegisteredNames_ReturnsNothing(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenOneSagaWithUnsentMessagesAndOneWithout())
            .When(_ => fixture.WhenLookingForPendingMessagesWithNoRegisteredNames())
            .Then(_ => fixture.ThenNoPendingMessagesShouldBeFound())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void FindPendingKeysAsync_RequiresTheExactSagaNameAndReceipt(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenPendingDeliveriesWithMatchingDifferentAndMissingReceipts())
            .When(_ => fixture.WhenLookingForPendingKeysByReceipt())
            .Then(_ => fixture.ThenOnlyTheMatchingKeysShouldBeFound())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void FindPendingKeysAsync_KeepsEquivalentJsonEncodings(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenEquivalentReceiptEncodings())
            .When(_ => fixture.WhenLookingForPendingKeysByReceipt())
            .Then(_ => fixture.ThenBothEncodingsShouldBeFound())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void FindPendingKeysAsync_WithACancelledToken_CancelsTheLookup(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenAnEmptyStore())
            .When(_ => fixture.WhenLookingForPendingKeysWithACancelledToken())
            .Then(_ => fixture.ThenTheLookupShouldBeCancelled())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void FindAsync_ForAnotherSagaNameWithTheSameKey_FindsNothing(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenTheSagaIsStoredWith("""{"Step":1}"""))
            .When(_ => fixture.WhenFindingAnotherSagaWithTheSameKey())
            .Then(_ => fixture.ThenNothingShouldBeFound())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void FindPendingKeysAsync_IgnoresTheMessageBodyAndLaterDeliveries(TFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenTheReceiptOnlyOccursInTheBodyOrTail())
            .When(_ => fixture.WhenLookingForPendingKeysByReceipt())
            .Then(_ => fixture.ThenNoCandidatesShouldNeedReloading())
            .BDDfy();
    }
}

public class InMemorySagaStateStoreTests : SagaStateStoreContractTests<InMemorySagaStateStoreFixture>
{
}

[Trait("Category", "Integration")]
public class SqlServerSagaStateStoreTests : SagaStateStoreContractTests<SqlServerSagaStateStoreFixture>
{
}

[Trait("Category", "Integration")]
public class PostgreSqlSagaStateStoreTests : SagaStateStoreContractTests<PostgreSqlSagaStateStoreFixture>
{
}

[Trait("Category", "Integration")]
public class MongoDbSagaStateStoreTests : SagaStateStoreContractTests<MongoDbSagaStateStoreFixture>
{
}

[Trait("Category", "Integration")]
public class AzureTableSagaStateStoreTests : SagaStateStoreContractTests<AzureTableSagaStateStoreFixture>
{
    [SkippableTheory]
    [AutoData]
    public async Task ReadPageAsync_AliasesCannotSkipCanonicalRows(AzurePendingPagesFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAnEscapedAliasBeforeAValidPendingRow())
                .When(_ => fixture.WhenReadingOnePhysicalRowAtATime())
                .Then(_ => fixture.ThenOnlyTheCanonicalRowIsReachable())
                .BDDfy();
        }
    }

    [SkippableTheory]
    [AutoData]
    public void ADeadlineExceedingTheHistoryLimitCannotAdvanceTheEntity(AzureTableSagaStateStoreFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();
        this.When(_ => fixture.WhenTheDeadlineDoesNotFitTheHistoryProperty())
            .Then(_ => fixture.ThenTheOversizedHistoryDoesNotReplaceTheRecord())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void FindPendingKeysAsync_SkipsAnUnpairedSurrogateAndKeepsMatchingReceipts(AzureTableSagaStateStoreFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();

        this.Given(_ => fixture.GivenEquivalentReceiptEncodings())
            .And(_ => fixture.AndAnUnpairedSurrogateInAnotherReceipt())
            .When(_ => fixture.WhenLookingForPendingKeysByReceipt())
            .Then(_ => fixture.ThenBothEncodingsShouldBeFound())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public async Task FindPendingKeysAsync_RequiresMatchingTerminalReceiptsAcrossPages(AzurePendingPagesFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();
        await using (fixture)
        {
            this.Given(_ => fixture.GivenMoreThanOnePageOfPendingRecords())
                .When(_ => fixture.WhenLookingForPendingKeysByReceipt())
                .Then(_ => fixture.ThenOnlyMatchingKeysAreReturnedOnce())
                .BDDfy();
        }
    }
}
