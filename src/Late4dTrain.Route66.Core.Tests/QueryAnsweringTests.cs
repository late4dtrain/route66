using AutoFixture.Xunit2;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class QueryAnsweringTests
{
    [Theory]
    [AutoData]
    public void ReceivedQuery_IsAnsweredWithItsResultInItsConversation(QueryAnsweringFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatAnswersGetDinner())
            .When(_ => fixture.WhenGetDinnerArrives())
            .Then(_ => fixture.ThenItsHandlerShouldHaveRunInTheAskersConversation())
            .And(_ => fixture.ThenTheAnswerShouldCarryTheDinner())
            .And(_ => fixture.ThenTheAnswerShouldBeCausedByTheQueryInItsConversation())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ReceivedQuery_WhoseHandlerReturnsNull_IsAnsweredWithNoData(QueryAnsweringFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatAnswersGetDinner())
            .When(_ => fixture.WhenGetDinnerArrivesForADinnerThatDoesntExist())
            .Then(_ => fixture.ThenTheAnswerShouldHaveNoData())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ReceivedQuery_WhoseHandlerThrows_IsAnsweredWithTheFailureAndLogged(QueryAnsweringFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatAnswersGetDinner())
            .When(_ => fixture.WhenGetDinnerArrivesWhileTheKitchenIsClosed())
            .Then(_ => fixture.ThenTheAnswerShouldBeAFailure("System.InvalidOperationException", "The kitchen is closed."))
            .And(_ => fixture.ThenTheFailureShouldBeLoggedAsAnError())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ReceivedQuery_WhoseHandlerRequestsDeadLetter_IsRejectedAndReturnsTheFailureToItsCaller(QueryAnsweringFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatAnswersGetDinner())
            .When(_ => fixture.WhenGetDinnerArrivesAndItsHandlerRequestsDeadLetter())
            .Then(_ => fixture.ThenItShouldBeRejectedWithAFailedAnswerFrom(
                "Late4dTrain.Route66.Receiving.DeadLetterMessageException", "This dinner query cannot be fulfilled."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ReceivedQuery_ThatCantBeRead_IsRejectedWithAFailedAnswer(QueryAnsweringFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatAnswersGetDinner())
            .When(_ => fixture.WhenGetDinnerArrivesWithDataThatIsntJson())
            .Then(_ => fixture.ThenItShouldBeRejectedWithAFailedAnswer("The data couldn't be read as*"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ReceivedMessage_OfATypeNotReceivedHere_IsRejectedWithAFailedAnswerInCaseItIsAQuery(QueryAnsweringFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatAnswersGetDinner())
            .When(_ => fixture.WhenAMessageOfAnotherTypeArrives())
            .Then(_ => fixture.ThenItShouldBeRejectedWithAFailedAnswer("No message type is received here under the name*"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ReceivedCommand_ThatCantBeRead_IsRejectedWithoutAnAnswer(QueryAnsweringFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatAnswersGetDinner())
            .When(_ => fixture.WhenACookDinnerArrivesWithDataThatIsntJson())
            .Then(_ => fixture.ThenItShouldBeRejectedWithoutAnAnswer())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ReceivedQuery_DeliveredAgain_IsAnsweredAgainEvenWhenHandledMessagesAreRemembered(QueryAnsweringFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatAnswersGetDinnerAndRemembersHandledMessages())
            .And(_ => fixture.GivenItsCacheFailsWheneverItIsUsed())
            .When(_ => fixture.WhenGetDinnerArrivesTwice())
            .Then(_ => fixture.ThenBothDeliveriesShouldBeAnswered())
            .And(_ => fixture.ThenTheHandledMessageStoreShouldNeverHaveBeenUsed())
            .BDDfy();
    }
}
