using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class MessageTypeNamesFixture
{
    private string? _name;
    private Action? _nameAction;

    public void WhenGettingTheNameOfANamedMessage()
    {
        _name = MessageTypeNames.Get(typeof(DinnerIsReady));
    }

    public void WhenGettingTheNameOfAnUnnamedMessage()
    {
        _name = MessageTypeNames.Get(typeof(DinnerCancelled));
    }

    public void WhenGettingTheNameOfAMessageDerivedFromANamedMessage()
    {
        _name = MessageTypeNames.Get(typeof(DinnerIsReadyLate));
    }

    public void WhenNamingAMessageTypeWithAnEmptyName()
    {
        _nameAction = () => _ = new MessageTypeAttribute(" ");
    }

    public void ThenTheNameShouldBe(string expectedName)
    {
        _name.Should().Be(expectedName);
    }

    public void ThenNamingShouldFailBecauseTheNameIsEmpty()
    {
        _nameAction.Should().NotBeNull();

        _nameAction!.Should().Throw<ArgumentException>().WithMessage("A message type name can't be empty.*");
    }

    [MessageType("com.late4dtrain.dinner.ready.v1")]
    public record DinnerIsReady(Guid DinnerId) : IEvent
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record DinnerIsReadyLate(Guid DinnerId) : DinnerIsReady(DinnerId);

    public sealed record DinnerCancelled(Guid DinnerId) : IEvent
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }
}
