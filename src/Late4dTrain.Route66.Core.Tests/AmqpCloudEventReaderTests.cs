using AutoFixture.Xunit2;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class AmqpCloudEventReaderTests
{
    [Theory]
    [AutoData]
    public void TryRead_WithUnderscorePrefixedProperties_ReadsEveryAttribute(AmqpCloudEventReaderFixture fixture)
    {
        this.Given(_ => fixture.GivenPropertiesWithThePrefix("cloudEvents_"))
            .When(_ => fixture.WhenReadingThem())
            .Then(_ => fixture.ThenEveryAttributeShouldBeRead())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void TryRead_WithColonPrefixedProperties_ReadsEveryAttribute(AmqpCloudEventReaderFixture fixture)
    {
        this.Given(_ => fixture.GivenPropertiesWithThePrefix("cloudEvents:"))
            .When(_ => fixture.WhenReadingThem())
            .Then(_ => fixture.ThenEveryAttributeShouldBeRead())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void TryRead_WithValuesAsUtf8Bytes_ReadsThemAsText(AmqpCloudEventReaderFixture fixture)
    {
        this.Given(_ => fixture.GivenPropertiesAsUtf8Bytes())
            .When(_ => fixture.WhenReadingThem())
            .Then(_ => fixture.ThenEveryAttributeShouldBeRead())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void TryRead_WithoutCorrelationOrCausation_StartsANewConversation(AmqpCloudEventReaderFixture fixture)
    {
        this.Given(_ => fixture.GivenPropertiesWithoutCorrelationOrCausation())
            .When(_ => fixture.WhenReadingThem())
            .Then(_ => fixture.ThenTheCorrelationIdShouldBeTheMessageIdAndThereShouldBeNoCause())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void TryRead_WithoutAType_RejectsTheMessage(AmqpCloudEventReaderFixture fixture)
    {
        this.Given(_ => fixture.GivenPropertiesWithoutAType())
            .When(_ => fixture.WhenReadingThem())
            .Then(_ => fixture.ThenItShouldBeRejectedBecause("The message has no CloudEvents type, so there's no way to tell what it is."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void TryRead_WithAnotherSpecVersion_RejectsTheMessage(AmqpCloudEventReaderFixture fixture)
    {
        this.Given(_ => fixture.GivenPropertiesForSpecVersion("0.3"))
            .When(_ => fixture.WhenReadingThem())
            .Then(_ => fixture.ThenItShouldBeRejectedBecause("CloudEvents spec version 0.3 isn't supported; expected 1.0."))
            .BDDfy();
    }
}
