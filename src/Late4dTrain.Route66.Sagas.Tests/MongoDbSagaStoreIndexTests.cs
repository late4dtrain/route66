using AutoFixture.Xunit2;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

// The resender only searches cheaply if MongoDB uses the partial index EnsureCreated makes, and it does that only for a
// query that includes the index's own condition.
public class MongoDbSagaStoreIndexTests
{
    [SkippableTheory]
    [Trait("Category", "Integration")]
    [AutoData]
    public void ReadPageAsync_SkipsDocumentsThatCannotBeLoaded(MongoDbSagaStoreIndexFixture fixture)
    {
        fixture.SkipUnlessMongoDbIsAvailable();
        using (fixture)
        {
            this.Given(_ => fixture.GivenACollectionTheStoreHasCreated())
                .And(_ => fixture.AndMalformedVersionsAndPayloadFields())
                .Then(_ => fixture.AndOnlyCanonicalKeysCanOccupyAPhysicalPage())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public void TheResendersQuery_IncludesTheConditionTheUnsentIndexIsBuiltOn(MongoDbSagaStoreIndexFixture fixture)
    {
        this.Given(_ => fixture.GivenTheResendersQuery())
            .Then(_ => fixture.ThenTheResendersQueryShouldIncludeTheIndexsCondition())
            .BDDfy();
    }

    [SkippableTheory]
    [Trait("Category", "Integration")]
    [AutoData]
    public void PendingLookup_SkipsAnArrayContainingAStringAndFindsTheMatchingBatch(MongoDbSagaStoreIndexFixture fixture)
    {
        fixture.SkipUnlessMongoDbIsAvailable();

        using (fixture)
        {
            this.Given(_ => fixture.GivenACollectionTheStoreHasCreated())
                .And(_ => fixture.AndAnArrayContainingThePendingJson())
                .And(_ => fixture.AndMalformedAndAliasedIdentities())
                .When(_ => fixture.WhenFindingPendingDeliveries())
                .Then(_ => fixture.ThenOnlyTheStringBatchShouldMatch())
                .And(_ => fixture.AndOnlyTheStringBatchCanOccupyAResenderPage())
                .And(_ => fixture.AndOnlyCanonicalKeysCanOccupyAPhysicalPage())
                .BDDfy();
        }
    }

    [SkippableTheory]
    [Trait("Category", "Integration")]
    [AutoData]
    public void TheResendersQuery_ReadsTheUnsentIndexInsteadOfScanningTheCollection(MongoDbSagaStoreIndexFixture fixture)
    {
        fixture.SkipUnlessMongoDbIsAvailable();

        using (fixture)
        {
            this.Given(_ => fixture.GivenACollectionTheStoreHasCreated())
                .When(_ => fixture.WhenMongoDbPlansTheResendersQuery())
                .Then(_ => fixture.ThenItShouldReadTheUnsentIndexAndNotScanTheCollection())
                .BDDfy();
        }
    }
}
