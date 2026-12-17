using AutoFixture.Xunit2;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

[Trait("Category", "Integration")]
public class RabbitMqEntityCreationBrokerTests
{
    [RabbitMqBrokerTheory]
    [AutoData]
    public void EnsureCreated_DeclaresTheQueuesAndExchange_AndBindsTheEventQueueToTheExchangeTheApplicationPublishesTo(RabbitMqEntityCreationBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatSendsAndReceivesMakeDinnerAndPublishesAndReceivesDinnerIsReady())
            .When(_ => fixture.WhenTheApplicationStarts())
            .And(_ => fixture.WhenItSendsMakeDinnerAndPublishesDinnerIsReady())
            .Then(_ => fixture.ThenTheCommandAndTheEventShouldBeHandled())
            .And(_ => fixture.ThenTheQueuesShouldBeQuorumQueuesThatDeadLetterToTheirOwnDeadLetterQueues())
            .And(_ => fixture.ThenTheExchangeShouldBeADurableTopicExchange())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void EnsureCreated_WithBoundTo_ReceivesAnEventAnotherApplicationPublishes(RabbitMqEntityCreationBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatReceivesDinnerIsReadyFromAQueueBoundToAnotherApplicationsExchange())
            .When(_ => fixture.WhenTheApplicationStarts())
            .And(_ => fixture.WhenAnotherApplicationPublishesDinnerIsReadyWithRoutingKeyDinnerReady())
            .Then(_ => fixture.ThenTheEventShouldBeHandled())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void EnsureCreated_QueueRejectingAMessage_DeadLettersItToTheQueueItCreatedForThat(RabbitMqEntityCreationBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatReceivesMakeDinner())
            .When(_ => fixture.WhenTheApplicationStarts())
            .And(_ => fixture.WhenAMessageItCanNeverHandleArrives())
            .Then(_ => fixture.ThenItShouldEndUpInTheDeadLetterQueueEnsureCreatedMade())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void EnsureCreated_WhenAQueueAndExchangeExistWithOtherSettings_LeavesThemAlone(RabbitMqEntityCreationBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAClassicQueueAndAFanoutExchangeWithTheSameNamesAlreadyExist())
            .And(_ => fixture.GivenAnApplicationThatSendsAndReceivesMakeDinnerAndPublishesAndReceivesDinnerIsReady())
            .When(_ => fixture.WhenTheApplicationStarts())
            .Then(_ => fixture.ThenTheExistingQueueAndExchangeShouldBeLeftAsTheyWere())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void EnsureCreated_ForAnEventQueueWithNoExchangeToBindTo_WarnsThatNoEventsWillReachIt(RabbitMqEntityCreationBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatReceivesDinnerIsReadyWithoutSayingWhereFrom())
            .When(_ => fixture.WhenTheApplicationStarts())
            .Then(_ => fixture.ThenItShouldWarnThatTheQueueIsntBoundToAnyExchange())
            .BDDfy();
    }
}
