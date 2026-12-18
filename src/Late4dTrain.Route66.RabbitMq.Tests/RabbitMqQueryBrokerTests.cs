using AutoFixture.Xunit2;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

[Trait("Category", "Integration")]
public class RabbitMqQueryBrokerTests
{
    [RabbitMqBrokerTheory]
    [AutoData]
    public void RemovedReplyQueue_DoesNotRedeliverOrBlockTheNextQuery(RabbitMqQueryBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueryWhoseReplyQueueWasRemovedBeforeDelivery())
            .And(_ => fixture.GivenAFrontOfHouseThatQueriesThatQueue())
            .When(_ => fixture.WhenTheFrontOfHouseAsksForADinner())
            .Then(_ => fixture.ThenItShouldGetTheDinner())
            .And(_ => fixture.ThenEachRequestShouldHaveRunOnce())
            .And(_ => fixture.ThenTheQueueShouldBeEmpty())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void Query_AnsweredByAnotherApplication_ReturnsItsResultThroughDirectReplyTo(bool restricted, RabbitMqQueryBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAKitchenThatAnswersGetDinnerFromAQueue(restricted))
            .And(_ => fixture.GivenAFrontOfHouseThatQueriesThatQueue())
            .When(_ => fixture.WhenTheFrontOfHouseAsksForADinnerInAConversationBegunAtAnEntryPoint())
            .Then(_ => fixture.ThenItShouldGetTheDinner())
            .And(_ => fixture.ThenTheKitchensHandlerShouldHaveRunInThatConversation())
            .And(_ => fixture.ThenTheQueueShouldBeEmpty())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void Query_WhoseHandlerReturnsNull_ReturnsNull(RabbitMqQueryBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAKitchenThatAnswersGetDinnerFromAQueue())
            .And(_ => fixture.GivenAFrontOfHouseThatQueriesThatQueue())
            .When(_ => fixture.WhenTheFrontOfHouseAsksForADinnerThatDoesntExist())
            .Then(_ => fixture.ThenItShouldGetNull())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void Query_WhoseHandlerThrows_FailsWithQueryFailedExceptionAndIsntDeliveredAgain(RabbitMqQueryBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAKitchenThatAnswersGetDinnerFromAQueue())
            .And(_ => fixture.GivenAFrontOfHouseThatQueriesThatQueue())
            .When(_ => fixture.WhenTheFrontOfHouseAsksWhileTheKitchenIsClosed())
            .Then(_ => fixture.ThenItShouldFailWithTheKitchensError())
            .And(_ => fixture.ThenTheKitchensHandlerShouldHaveRunOnce())
            .And(_ => fixture.ThenTheQueueShouldBeEmpty())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void Query_ThatTheReceivingApplicationDoesntReceive_FailsWithQueryFailedExceptionAtOnce(RabbitMqQueryBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAKitchenThatOnlyReceivesCookDinnerFromTheQueue())
            .And(_ => fixture.GivenAFrontOfHouseThatQueriesThatQueue())
            .When(_ => fixture.WhenTheFrontOfHouseAsksForADinner())
            .Then(_ => fixture.ThenItShouldFailBecauseTheKitchenRejectedIt())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void Query_ThatNobodyAnswers_TimesOutAndExpiresFromTheQueue(RabbitMqQueryBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueueNobodyReceivesFrom())
            .And(_ => fixture.GivenAFrontOfHouseThatQueriesThatQueueWithAShortTimeout())
            .When(_ => fixture.WhenTheFrontOfHouseAsksForADinner())
            .Then(_ => fixture.ThenItShouldTimeOut())
            .And(_ => fixture.ThenTheQueryShouldHaveExpiredFromTheQueue())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void Query_ToAQueueThatDoesntExist_FailsAtOnce(RabbitMqQueryBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAFrontOfHouseThatQueriesAQueueThatDoesntExist())
            .When(_ => fixture.WhenTheFrontOfHouseAsksForADinner())
            .Then(_ => fixture.ThenItShouldFailBecauseNoQueueReceivedIt())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void ManyQueriesAtOnce_EachGetTheirOwnAnswer(RabbitMqQueryBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAKitchenThatAnswersGetDinnerFromAQueueFourAtATime())
            .And(_ => fixture.GivenAFrontOfHouseThatQueriesThatQueue())
            .When(_ => fixture.WhenTheFrontOfHouseAsksForTwentyDinnersAtOnce())
            .Then(_ => fixture.ThenEachShouldGetItsOwnDinner())
            .BDDfy();
    }
}
