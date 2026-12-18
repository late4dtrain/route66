using AutoFixture.Xunit2;
using Azure.Core.Amqp;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class ServiceBusQueryTests
{
    [Theory]
    [AutoData]
    public void AnswerReceiver_AfterCancellation_IgnoresTheLateAnswerAndDeliversTheNext(ServiceBusQueryFixture fixture)
    {
        this.Given(_ => fixture.GivenAFrontOfHouseThatQueriesTheKitchen())
            .And(_ => fixture.GivenTheFirstQueryWasCancelledAfterSending())
            .When(_ => fixture.WhenItAsksForADinner())
            .And(_ => fixture.WhenTheCancelledQueryIsAnswered())
            .Then(_ => fixture.ThenOnlyTheNewQueryShouldStillBeWaiting())
            .And(_ => fixture.ThenTheNextAnswerShouldCompleteTheNewQuery())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(AmqpMessageBodyType.Value)]
    [InlineAutoData(AmqpMessageBodyType.Sequence)]
    public void AnswerReceiver_UnsupportedAmqpBody_IgnoresItAndWarns(AmqpMessageBodyType type, ServiceBusQueryFixture fixture)
    {
        fixture.GivenAFrontOfHouseThatQueriesTheKitchen();
        fixture.WhenItAsksForADinner();
        fixture.WhenAnUnsupportedBodyArrivesAsAnAnswer(type);
        fixture.ThenItShouldBeIgnoredWithAWarning();
        fixture.WhenTheKitchensAnswerArrives();
        fixture.ThenItShouldGetTheDinner();
    }

    [Theory]
    [AutoData]
    public void ReceivedQuery_WhenPublishingTheRejectionFails_StillDeadLettersOnce(ServiceBusQueryFixture fixture)
    {
        this.Given(_ => fixture.GivenAKitchenThatAnswersGetDinnerFromAQueue())
            .And(_ => fixture.GivenTheReplyCannotBeSent())
            .When(_ => fixture.WhenAPermanentlyRejectedQueryArrives())
            .Then(_ => fixture.ThenTheQueryShouldBe("dead-lettered"))
            .And(_ => fixture.ThenTheRejectionShouldBePreservedAndTheFailedReplyLogged())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ReceivedQuery_WhenPublishingANormalAnswerFails_AbandonsForRetry(ServiceBusQueryFixture fixture)
    {
        this.Given(_ => fixture.GivenAKitchenThatAnswersGetDinnerFromAQueue())
            .And(_ => fixture.GivenTheReplyCannotBeSent())
            .When(_ => fixture.WhenGetDinnerArrivesWithAnAnswerAddress())
            .Then(_ => fixture.ThenTheQueryShouldBe("abandoned"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void QueryAsync_SendsTheQueryWithItsAnswerAddress_AndReturnsTheAnswerThatComesBackToItsSession(ServiceBusQueryFixture fixture)
    {
        this.Given(_ => fixture.GivenAFrontOfHouseThatQueriesTheKitchen())
            .When(_ => fixture.WhenItAsksForADinner())
            .And(_ => fixture.WhenTheKitchensAnswerArrives())
            .Then(_ => fixture.ThenTheQueryShouldNameTheAnswerQueueAndSessionAndLiveAsLongAsTheTimeout())
            .And(_ => fixture.ThenTheAnswerReceiverShouldHaveStartedOnce())
            .And(_ => fixture.ThenItShouldGetTheDinner())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void QueryAsync_TwoAtOnceBeforeTheAnswerReceiverHasStarted_StartItOnce(ServiceBusQueryFixture fixture)
    {
        this.Given(_ => fixture.GivenAFrontOfHouseThatQueriesTheKitchen())
            .And(_ => fixture.GivenTheAnswerReceiverIsSlowToStart())
            .When(_ => fixture.WhenItAsksForTwoDinnersWhileTheAnswerReceiverIsStarting())
            .Then(_ => fixture.ThenTheAnswerReceiverShouldHaveStartedOnce())
            .And(_ => fixture.ThenBothQueriesShouldHaveBeenSent())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void QueryAsync_WhenTheAnswerIsAFailure_ThrowsQueryFailedException(ServiceBusQueryFixture fixture)
    {
        this.Given(_ => fixture.GivenAFrontOfHouseThatQueriesTheKitchen())
            .When(_ => fixture.WhenItAsksForADinner())
            .And(_ => fixture.WhenTheKitchenAnswersWithAFailure())
            .Then(_ => fixture.ThenItShouldFailWithTheKitchensError())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void QueryAsync_WhenSendingFails_ThrowsAndStopsWaiting(ServiceBusQueryFixture fixture)
    {
        this.Given(_ => fixture.GivenAFrontOfHouseThatQueriesTheKitchen())
            .And(_ => fixture.GivenTheNamespaceCantBeReached())
            .When(_ => fixture.WhenItAsksForADinner())
            .Then(_ => fixture.ThenItShouldFailWithTheSendersErrorAndNothingShouldBeWaiting())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AnswerReceiver_WhenAMessageThatIsntACloudEventArrives_IgnoresItAndWarns(ServiceBusQueryFixture fixture)
    {
        this.Given(_ => fixture.GivenAFrontOfHouseThatQueriesTheKitchen())
            .When(_ => fixture.WhenAMessageWithoutCloudEventsPropertiesArrivesAsAnAnswer())
            .Then(_ => fixture.ThenItShouldBeIgnoredWithAWarning())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ReceivedQuery_IsAnsweredToItsReplyToAndSession_AndCompleted(ServiceBusQueryFixture fixture)
    {
        this.Given(_ => fixture.GivenAKitchenThatAnswersGetDinnerFromAQueue())
            .When(_ => fixture.WhenGetDinnerArrivesWithAnAnswerAddress())
            .Then(_ => fixture.ThenTheAnswerShouldGoToTheAnswerQueueInTheAskersSession())
            .And(_ => fixture.ThenTheAnswerShouldCarryTheDinner())
            .And(_ => fixture.ThenTheQueryShouldBe("completed"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ReceivedQuery_WhoseHandlerThrows_IsAnsweredWithTheFailure_AndCompleted(ServiceBusQueryFixture fixture)
    {
        this.Given(_ => fixture.GivenAKitchenThatAnswersGetDinnerFromAQueue())
            .When(_ => fixture.WhenGetDinnerArrivesWhileTheKitchenIsClosed())
            .Then(_ => fixture.ThenTheAnswerShouldBeAFailure("System.InvalidOperationException"))
            .And(_ => fixture.ThenTheQueryShouldBe("completed"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ReceivedQuery_WithoutAReplyTo_IsCompletedAndTheMissingAddressLogged(ServiceBusQueryFixture fixture)
    {
        this.Given(_ => fixture.GivenAKitchenThatAnswersGetDinnerFromAQueue())
            .When(_ => fixture.WhenGetDinnerArrivesWithoutAnAnswerAddress())
            .Then(_ => fixture.ThenNoAnswerShouldBeSentAndTheMissingAddressLogged())
            .And(_ => fixture.ThenTheQueryShouldBe("completed"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ReceivedMessage_OfATypeNotReceivedHere_WithAReplyTo_GetsAFailedAnswer_AndIsDeadLettered(ServiceBusQueryFixture fixture)
    {
        this.Given(_ => fixture.GivenAKitchenThatAnswersGetDinnerFromAQueue())
            .When(_ => fixture.WhenAQueryOfAnotherTypeArrivesWithAnAnswerAddress())
            .Then(_ => fixture.ThenTheAnswerShouldBeAFailure("route66.rejected"))
            .And(_ => fixture.ThenTheQueryShouldBe("dead-lettered"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Query_WithoutAnAnswerQueue_FailsDuringAddRoute66(ServiceBusQueryFixture fixture)
    {
        this.When(_ => fixture.WhenAQueryIsRoutedWithoutAnAnswerQueue())
            .Then(_ => fixture.ThenItShouldFailWith("*GetDinner is sent as a query over Service Bus, which needs an AnswerQueue: the session-enabled queue its answers come back to."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_OfAQueryFromATopicSubscription_Fails(ServiceBusQueryFixture fixture)
    {
        this.When(_ => fixture.WhenAQueryIsReceivedFromATopicSubscription())
            .Then(_ => fixture.ThenItShouldFailWith("*GetDinner is a query, which is received from a queue, not from a topic subscription."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void EnsureCreated_CreatesTheAnswerQueueWithSessions_AndTheQueuesQueriesGoTo(ServiceBusQueryFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatQueriesOneQueueAndAnswersFromAnotherWithEnsureCreated())
            .When(_ => fixture.WhenTheApplicationStarts())
            .Then(_ => fixture.ThenTheQueuesAndTheAnswerQueueWithSessionsShouldBeCreated())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void EnsureCreated_WhenTheAnswerQueueExistsWithoutSessions_FailsSayingSo(ServiceBusQueryFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatQueriesOneQueueAndAnswersFromAnotherWithEnsureCreated())
            .And(_ => fixture.GivenTheAnswerQueueAlreadyExistsWithoutSessions())
            .When(_ => fixture.WhenTheApplicationIsStarting())
            .Then(_ => fixture.ThenItShouldFailWith("Queue front-of-house-answers is the answer queue, but it doesn't have sessions, which answers need.*"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseAzureServiceBus_FromAppSettings_TakesTheAnswerQueueQueryRoutesAndReceivedQueries(ServiceBusQueryFixture fixture)
    {
        this.Given(_ => fixture.GivenAppSettings("""
                {
                  "Route66": {
                    "MessageTypeAssemblies": [ "Late4dTrain.Route66.AzureServiceBus.Tests" ],
                    "AzureServiceBus": {
                      "ConnectionString": "Endpoint=sb://route66-tests.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=cm91dGU2Ng==",
                      "AnswerQueue": "front-of-house-answers",
                      "QueryTimeout": "00:00:05",
                      "EnsureCreated": true,
                      "Query": [ { "MessageType": "com.late4dtrain.queries.dinner.get.v1", "Queue": "kitchen-queries" } ],
                      "Receive": [ { "MessageType": "com.late4dtrain.queries.menu.get.v1", "Queue": "bar-queries" } ]
                    }
                  }
                }
                """))
            .When(_ => fixture.WhenRoute66IsAddedFromConfiguration())
            .Then(_ => fixture.ThenEnsureCreatedShouldCreateBothQueuesAndTheAnswerQueue())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseAzureServiceBus_FromAppSettings_ReceivingAQueryFromATopic_FailsNamingTheRoute(ServiceBusQueryFixture fixture)
    {
        this.Given(_ => fixture.GivenAppSettings("""
                { "Route66": { "MessageTypeAssemblies": [ "Late4dTrain.Route66.AzureServiceBus.Tests" ], "AzureServiceBus": {
                  "ConnectionString": "Endpoint=sb://route66-tests.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=cm91dGU2Ng==",
                  "Receive": [ { "MessageType": "com.late4dtrain.queries.menu.get.v1", "Topic": "bar-events", "Subscription": "bar" } ] } } }
                """))
            .When(_ => fixture.WhenAddingRoute66FromConfiguration())
            .Then(_ => fixture.ThenItShouldFailWith("Route66:AzureServiceBus:Receive:0 receives *GetMenu, a query. Specify a Queue and omit Topic and Subscription."))
            .BDDfy();
    }
}
