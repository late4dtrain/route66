using AutoFixture.Xunit2;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqEntityCreationTests
{
    [Theory]
    [AutoData]
    public void EnsureCreated_DeclaresEveryQueueAndExchangeTheRoutesUse_AndBindsEventQueues(RabbitMqEntityCreationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatCallsEnsureCreatedTwice())
            .When(_ => fixture.WhenTheServiceProviderIsBuilt())
            .Then(_ => fixture.ThenEveryQueueSentToOrReceivedFromShouldBeDeclared())
            .And(_ => fixture.ThenEveryExchangePublishedOrBoundToShouldBeDeclared())
            .And(_ => fixture.ThenEventQueuesShouldBeBoundByBoundToOrElseByThePublishingRoute())
            .And(_ => fixture.ThenOnlyTheEventQueueWithNothingToBindToShouldBeUnbound())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void EnsureCreated_CalledTwice_RunsOnceBeforeAnyOtherHostedService(RabbitMqEntityCreationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatCallsEnsureCreatedTwice())
            .When(_ => fixture.WhenTheServiceProviderIsBuilt())
            .Then(_ => fixture.ThenTheCreationShouldRunBeforeAnyOtherHostedService())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void BoundTo_WithoutEnsureCreated_DeclaresNothing(RabbitMqEntityCreationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationWithBoundToButWithoutEnsureCreated())
            .When(_ => fixture.WhenTheServiceProviderIsBuilt())
            .Then(_ => fixture.ThenNoCreationShouldBeRegistered())
            .BDDfy();
    }
}
