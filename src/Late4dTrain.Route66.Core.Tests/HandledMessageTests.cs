using AutoFixture.Xunit2;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class HandledMessageTests
{
    [Theory]
    [AutoData]
    public void RememberHandledMessages_WhenAMessageIsDeliveredAgain_SkipsItAndSettlesItAsHandled(HandledMessageFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatRemembersHandledMessages())
            .When(_ => fixture.WhenPlaceOrderIsDeliveredTwice())
            .Then(_ => fixture.ThenTheHandlerShouldHaveRun(1))
            .And(_ => fixture.ThenBothDeliveriesShouldBeSettledAsHandled())
            .And(_ => fixture.ThenTheMessageShouldBeRememberedUnderTheApplicationsSourceForTheWindow())
            .And(_ => fixture.ThenTheSecondDeliveryShouldBeLoggedAndCountedAsSkipped())
            .BDDfy();
    }

    [Theory]
    [InlineData("urn:shop:a", "42", "urn:shop:b", "42")]
    [InlineData("urn:shop", "a:42", "urn:shop:a", "42")]
    [InlineData("", "42", "urn:shop", "42")]
    [InlineData("urn:shop", "42", "urn:shop", "43")]
    public void RememberHandledMessages_DistinguishesTheSourceAndIdOfEachDelivery(
        string firstSource, string firstId, string secondSource, string secondId)
    {
        var fixture = new HandledMessageFixture();
        this.Given(_ => fixture.GivenAnApplicationThatRemembersHandledMessages())
            .When(_ => fixture.WhenBothOrdersAreDeliveredTwice(firstSource, firstId, secondSource, secondId))
            .Then(_ => fixture.ThenEachOrderShouldHaveBeenHandledOnce(firstId, secondId))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void RememberHandledMessages_WhenTheHandlerFailed_HandlesTheRedelivery(HandledMessageFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatRemembersHandledMessages())
            .And(_ => fixture.GivenItsHandlerFailsTheFirstTime())
            .When(_ => fixture.WhenPlaceOrderIsDeliveredTwice())
            .Then(_ => fixture.ThenTheHandlerShouldHaveRun(1))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void RememberHandledMessages_WhenTheCacheCantBeReached_HandlesEveryDeliveryAndWarns(HandledMessageFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatRemembersHandledMessages())
            .And(_ => fixture.GivenTheCacheCantBeReached())
            .When(_ => fixture.WhenPlaceOrderIsDeliveredTwice())
            .Then(_ => fixture.ThenTheHandlerShouldHaveRun(2))
            .And(_ => fixture.ThenBothDeliveriesShouldBeSettledAsHandled())
            .And(_ => fixture.ThenTheFailuresToReachTheCacheShouldBeLoggedAsWarnings())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void RememberHandledMessages_InTwoApplicationsSharingACache_LetsEachHandleTheMessage(HandledMessageFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatRemembersHandledMessages())
            .And(_ => fixture.GivenAnotherApplicationSharingTheCache())
            .When(_ => fixture.WhenPlaceOrderIsDeliveredToBothApplications())
            .Then(_ => fixture.ThenTheHandlerShouldHaveRun(2))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void RememberHandledMessages_WithoutADistributedCache_FailsWhenTheStoreIsResolved(HandledMessageFixture fixture)
    {
        this.When(_ => fixture.WhenTheStoreIsResolvedWithoutACache())
            .Then(_ => fixture.ThenItShouldFailWith<InvalidOperationException>("RememberHandledMessages needs an IDistributedCache.*"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void RememberHandledMessages_WithAWindowThatIsntPositive_Throws(HandledMessageFixture fixture)
    {
        this.When(_ => fixture.WhenRememberHandledMessagesIsGivenAWindowOf(TimeSpan.Zero))
            .Then(_ => fixture.ThenItShouldFailWith<ArgumentOutOfRangeException>("The time to remember handled messages for must be positive.*"))
            .BDDfy();
    }
}
