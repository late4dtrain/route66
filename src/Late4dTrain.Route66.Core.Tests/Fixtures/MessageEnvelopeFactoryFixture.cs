using System.Text;
using System.Text.Json;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Shouldly;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class MessageEnvelopeFactoryFixture
{
    private const string HandledMessageId = "handled-message-id";
    private const string ConversationId = "conversation-id";
    private const string ConversationFromRequest = "conversation-from-request";

    private readonly List<MessageEnvelope> _envelopes = new();
    private MessageEnvelopeFactory? _factory;
    private MakeDinner? _makeDinner;
    private Action? _createFactoryAction;

    public void GivenAFactoryForThisApplication()
    {
        _factory = new MessageEnvelopeFactory(new Uri("https://late4dtrain.com/route66-tests"));
    }

    public void WhenCreatingAnEnvelopeForMakeDinner()
    {
        _makeDinner = new MakeDinner(Guid.NewGuid());
        _envelopes.Add(CreateEnvelope(_makeDinner));
    }

    public void WhenCreatingTwoEnvelopesForTheSameMakeDinner()
    {
        _makeDinner = new MakeDinner(Guid.NewGuid());
        _envelopes.Add(CreateEnvelope(_makeDinner));
        _envelopes.Add(CreateEnvelope(_makeDinner));
    }

    public void WhenCreatingAnEnvelopeForMakeDinnerWhileHandlingAnotherMessage()
    {
        using (MessageScope.BeginHandling(new MessageMetadata(HandledMessageId, ConversationId, null)))
        {
            WhenCreatingAnEnvelopeForMakeDinner();
        }
    }

    public void WhenCreatingAnEnvelopeForMakeDinnerInAConversationBegunAtAnEntryPoint()
    {
        using (MessageScope.BeginConversation(ConversationFromRequest))
        {
            WhenCreatingAnEnvelopeForMakeDinner();
        }
    }

    public void WhenCreatingAFactoryWithAnEmptySource()
    {
        _createFactoryAction = () => _ = new MessageEnvelopeFactory(new Uri(string.Empty, UriKind.Relative));
    }

    public void ThenTheEnvelopeShouldDescribeMakeDinnerAsACloudEvent()
    {
        var envelope = _envelopes.ShouldHaveSingleItem();
        var makeDinner = _makeDinner!;

        Guid.TryParse(envelope.Id, out _).ShouldBeTrue();
        envelope.Source.ShouldBe("https://late4dtrain.com/route66-tests");
        envelope.Type.ShouldBe("com.late4dtrain.dinner.make.v1");
        envelope.Time.ShouldBe(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        envelope.Time.Offset.ShouldBe(TimeSpan.Zero);
        envelope.DataContentType.ShouldBe("application/json");
        // Sent outside any handler, so it starts its own conversation.
        envelope.CorrelationId.ShouldBe(envelope.Id);
        JsonSerializer.Deserialize<MakeDinner>(Encoding.UTF8.GetString(envelope.Data.Span)).ShouldBe(makeDinner);
    }

    public void ThenTheEnvelopeShouldHaveNoCause()
    {
        _envelopes.ShouldHaveSingleItem().CausationId.ShouldBeNull();
    }

    public void ThenTheEnvelopesShouldHaveDifferentIds()
    {
        _envelopes.Count().ShouldBe(2);
        _envelopes.Select(envelope => envelope.Id).ShouldBeUnique();
    }

    public void ThenItShouldContinueTheHandledMessagesConversation()
    {
        var envelope = _envelopes.ShouldHaveSingleItem();

        envelope.CausationId.ShouldBe(HandledMessageId);
        envelope.CorrelationId.ShouldBe(ConversationId);
    }

    public void ThenItShouldJoinTheConversationWithoutACause()
    {
        var envelope = _envelopes.ShouldHaveSingleItem();

        envelope.CorrelationId.ShouldBe(ConversationFromRequest);
        envelope.CausationId.ShouldBeNull();
    }

    public void ThenCreatingTheFactoryShouldFailBecauseTheSourceIsEmpty()
    {
        _createFactoryAction.ShouldNotBeNull();

        _createFactoryAction!.ShouldThrow<ArgumentException>().Message.ShouldStartWith("The message source can't be empty.");
    }

    private MessageEnvelope CreateEnvelope(MakeDinner makeDinner)
    {
        return _factory!
            .CreateAsync(makeDinner, new SystemTextJsonMessageSerializer())
            .GetAwaiter()
            .GetResult();
    }

    [MessageType("com.late4dtrain.dinner.make.v1")]
    public sealed record MakeDinner(Guid DinnerId) : ICommand;
}
