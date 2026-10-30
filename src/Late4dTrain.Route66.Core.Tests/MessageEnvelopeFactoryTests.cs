using AutoFixture.Xunit2;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class MessageEnvelopeFactoryTests
{
    [Theory]
    [AutoData]
    public void CreateAsync_WhenAMessageIsSent_DescribesItWithTheCloudEventsAttributes(MessageEnvelopeFactoryFixture fixture)
    {
        this.Given(_ => fixture.GivenAFactoryForThisApplication())
            .When(_ => fixture.WhenCreatingAnEnvelopeForMakeDinner())
            .Then(_ => fixture.ThenTheEnvelopeShouldDescribeMakeDinnerAsACloudEvent())
            .And(_ => fixture.ThenTheEnvelopeShouldHaveNoCause())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CreateAsync_WhenTheSameMessageIsSentTwice_GivesEachSendItsOwnId(MessageEnvelopeFactoryFixture fixture)
    {
        this.Given(_ => fixture.GivenAFactoryForThisApplication())
            .When(_ => fixture.WhenCreatingTwoEnvelopesForTheSameMakeDinner())
            .Then(_ => fixture.ThenTheEnvelopesShouldHaveDifferentIds())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CreateAsync_WhileAHandlerIsRunning_ContinuesTheHandledMessagesConversation(MessageEnvelopeFactoryFixture fixture)
    {
        this.Given(_ => fixture.GivenAFactoryForThisApplication())
            .When(_ => fixture.WhenCreatingAnEnvelopeForMakeDinnerWhileHandlingAnotherMessage())
            .Then(_ => fixture.ThenItShouldContinueTheHandledMessagesConversation())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CreateAsync_InAConversationBegunAtAnEntryPoint_JoinsItWithoutACause(MessageEnvelopeFactoryFixture fixture)
    {
        this.Given(_ => fixture.GivenAFactoryForThisApplication())
            .When(_ => fixture.WhenCreatingAnEnvelopeForMakeDinnerInAConversationBegunAtAnEntryPoint())
            .Then(_ => fixture.ThenItShouldJoinTheConversationWithoutACause())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Constructor_WhenTheSourceIsEmpty_Throws(MessageEnvelopeFactoryFixture fixture)
    {
        this.When(_ => fixture.WhenCreatingAFactoryWithAnEmptySource())
            .Then(_ => fixture.ThenCreatingTheFactoryShouldFailBecauseTheSourceIsEmpty())
            .BDDfy();
    }
}
