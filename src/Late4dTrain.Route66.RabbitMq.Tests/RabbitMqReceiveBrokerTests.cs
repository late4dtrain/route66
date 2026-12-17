using AutoFixture.Xunit2;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

[Trait("Category", "Integration")]
public class RabbitMqReceiveBrokerTests
{
    [RabbitMqBrokerTheory]
    [AutoData]
    public void BrokerCancellation_ReattachesOneConsumerToTheRestoredQueue(RabbitMqReceiveBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatSendsAndReceivesMakeDinnerThroughAQueue())
            .When(_ => fixture.WhenTheBrokerCancelsTheConsumerByRemovingItsQueue())
            .Then(_ => fixture.ThenOneConsumerShouldReturnAndProcessAProbe())
            .And(_ => fixture.ThenItsHandlerShouldRunInANewConversation())
            .And(_ => fixture.ThenTheQueueShouldBeEmptyOnceReceivingStops())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void ChannelShutdown_ReattachesOneConsumerToTheExistingQueue(RabbitMqReceiveBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatSendsAndReceivesMakeDinnerThroughAQueue())
            .When(_ => fixture.WhenTheReceivingConnectionCloses())
            .Then(_ => fixture.ThenOneConsumerShouldReturnAndProcessAProbe())
            .And(_ => fixture.ThenItsHandlerShouldRunInANewConversation())
            .And(_ => fixture.ThenTheQueueShouldBeEmptyOnceReceivingStops())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void ReceivedCommand_IsHandledInItsOwnConversationAndAcknowledged(RabbitMqReceiveBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatSendsAndReceivesMakeDinnerThroughAQueue())
            .When(_ => fixture.WhenSendingMakeDinner())
            .Then(_ => fixture.ThenItsHandlerShouldRunInANewConversation())
            .And(_ => fixture.ThenTheQueueShouldBeEmptyOnceReceivingStops())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void ReceivedCommand_WhoseHandlerPublishesAnEvent_ContinuesTheConversationAcrossTheBroker(RabbitMqReceiveBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAMakeDinnerHandlerThatPublishesDinnerIsReadyToAnExchangeThisApplicationAlsoReceivesFrom())
            .When(_ => fixture.WhenSendingMakeDinnerInAConversationBegunAtAnEntryPoint())
            .Then(_ => fixture.ThenTheEventShouldArriveInTheSameConversationCausedByTheCommand())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void ReceivedCommand_WhoseHandlerFailsOnce_IsDeliveredAgainAndHandled(RabbitMqReceiveBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAMakeDinnerHandlerThatFailsTheFirstTime())
            .When(_ => fixture.WhenSendingMakeDinner())
            .Then(_ => fixture.ThenItShouldBeHandledOnTheSecondDelivery())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void ReceivedCommand_WhoseHandlerKeepsFailing_IsDeadLetteredAfterTheQuorumQueueDeliveryLimit(RabbitMqReceiveBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAFailingHandlerAndAQuorumQueueWithASmallDeliveryLimit())
            .When(_ => fixture.WhenSendingMakeDinner())
            .Then(_ => fixture.ThenItShouldBeDeadLetteredAfterTheAllowedRetries())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void Recoverability_ExhaustionDeadLettersBeforeTheQuorumQueueDeliveryLimit(RabbitMqReceiveBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAFailingHandlerWithOneLocalRetryBeforeDeadLettering())
            .When(_ => fixture.WhenSendingMakeDinner())
            .Then(_ => fixture.ThenItShouldBeDeadLetteredAfterAttempts(2))
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void ReceivedCommand_WhoseHandlerThrowsDeadLetterMessageException_IsDeadLetteredWithoutRetry(RabbitMqReceiveBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAMakeDinnerQueueWithDeadLetterRouting())
            .When(_ => fixture.WhenSendingMakeDinnerThatItsHandlerMustRejectPermanently())
            .Then(_ => fixture.ThenItShouldEndUpInTheDeadLetterQueueAfterOneDelivery())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void ReceivedMessage_OfATypeNotReceivedHere_IsRejectedToTheDeadLetterQueue(RabbitMqReceiveBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueueWithADeadLetterQueueThatOnlyMakeDinnerIsReceivedFrom())
            .When(_ => fixture.WhenACloudEventOfAnotherTypeIsPublishedToTheQueue())
            .Then(_ => fixture.ThenItShouldEndUpInTheDeadLetterQueueUnhandled())
            .BDDfy();
    }
}
