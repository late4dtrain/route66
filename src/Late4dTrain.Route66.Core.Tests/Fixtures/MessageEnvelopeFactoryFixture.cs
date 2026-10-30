using System.Text;
using System.Text.Json;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Serialization.SystemTextJson;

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
        var envelope = _envelopes.Should().ContainSingle().Subject;
        var makeDinner = _makeDinner!;

        Guid.TryParse(envelope.Id, out _).Should().BeTrue();
        envelope.Source.Should().Be("https://late4dtrain.com/route66-tests");
        envelope.Type.Should().Be("com.late4dtrain.dinner.make.v1");
        envelope.Time.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        envelope.Time.Offset.Should().Be(TimeSpan.Zero);
        envelope.DataContentType.Should().Be("application/json");
        // Sent outside any handler, so it starts its own conversation.
        envelope.CorrelationId.Should().Be(envelope.Id);
        JsonSerializer.Deserialize<MakeDinner>(Encoding.UTF8.GetString(envelope.Data.Span)).Should().Be(makeDinner);
    }

    public void ThenTheEnvelopeShouldHaveNoCause()
    {
        _envelopes.Should().ContainSingle().Which.CausationId.Should().BeNull();
    }

    public void ThenTheEnvelopesShouldHaveDifferentIds()
    {
        _envelopes.Should().HaveCount(2);
        _envelopes.Select(envelope => envelope.Id).Should().OnlyHaveUniqueItems();
    }

    public void ThenItShouldContinueTheHandledMessagesConversation()
    {
        var envelope = _envelopes.Should().ContainSingle().Subject;

        envelope.CausationId.Should().Be(HandledMessageId);
        envelope.CorrelationId.Should().Be(ConversationId);
    }

    public void ThenItShouldJoinTheConversationWithoutACause()
    {
        var envelope = _envelopes.Should().ContainSingle().Subject;

        envelope.CorrelationId.Should().Be(ConversationFromRequest);
        envelope.CausationId.Should().BeNull();
    }

    public void ThenCreatingTheFactoryShouldFailBecauseTheSourceIsEmpty()
    {
        _createFactoryAction.Should().NotBeNull();

        _createFactoryAction!.Should().Throw<ArgumentException>().WithMessage("The message source can't be empty.*");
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
