using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class MessageTypeNamesFixture
{
    private MessageTypeNames _typeNames = new();
    private readonly Dictionary<Type, string> _names = new();
    private string? _name;
    private Action? _action;

    public void GivenNoPrefix()
    {
        _typeNames = new MessageTypeNames();
    }

    public void GivenThePrefix(string prefix)
    {
        _typeNames = new MessageTypeNames(prefix);
    }

    public void WhenNamingANamedMessage()
    {
        _name = _typeNames.Get(typeof(DinnerIsReady));
    }

    public void WhenNamingAnUnnamedMessage()
    {
        _name = _typeNames.Get(typeof(DinnerCancelled));
    }

    public void WhenNamingUnnamedMessages()
    {
        foreach (var messageType in new[] { typeof(DinnerCancelled), typeof(HTTPDinnerRequested), typeof(DinnerIsReadyV2), typeof(Envelope<DinnerCancelled>) })
        {
            _names[messageType] = _typeNames.Get(messageType);
        }
    }

    public void WhenNamingAMessageDerivedFromANamedMessage()
    {
        _name = _typeNames.Get(typeof(DinnerIsReadyLate));
    }

    public void WhenNamingTwoClassesWithTheSameNameFromDifferentNamespaces()
    {
        _name = _typeNames.Get(typeof(Orders.Created));
        _action = () => _typeNames.Get(typeof(Invoices.Created));
    }

    public void WhenCreatingTheNamesWithAnEmptyPrefix()
    {
        _action = () => _ = new MessageTypeNames(".");
    }

    public void WhenNamingAMessageTypeWithAnEmptyName()
    {
        _action = () => _ = new MessageTypeAttribute(" ");
    }

    public void ThenTheNameShouldBe(string expectedName)
    {
        _name.Should().Be(expectedName);
    }

    public void ThenEachShouldBeNamedThePrefixAndItsClassNameInSnakeCase()
    {
        _names.Should().BeEquivalentTo(new Dictionary<Type, string>
        {
            [typeof(DinnerCancelled)] = "com.late4dtrain.dinner_cancelled",
            [typeof(HTTPDinnerRequested)] = "com.late4dtrain.http_dinner_requested",
            [typeof(DinnerIsReadyV2)] = "com.late4dtrain.dinner_is_ready_v2",
            [typeof(Envelope<DinnerCancelled>)] = "com.late4dtrain.envelope"
        });
    }

    public void ThenNamingTheSecondShouldFailBecauseTheNameIsTaken()
    {
        _name.Should().Be("com.late4dtrain.created");
        _action.Should().NotBeNull();

        _action!.Should().Throw<InvalidOperationException>().WithMessage(
            "Message types *Orders+Created and *Invoices+Created are both named \"com.late4dtrain.created\". Give one of them its own name with [MessageType].");
    }

    public void ThenCreatingShouldFailBecauseThePrefixIsEmpty()
    {
        _action.Should().NotBeNull();

        _action!.Should().Throw<ArgumentException>().WithMessage("A message type prefix can't be empty.*");
    }

    public void ThenNamingShouldFailBecauseTheNameIsEmpty()
    {
        _action.Should().NotBeNull();

        _action!.Should().Throw<ArgumentException>().WithMessage("A message type name can't be empty.*");
    }

    [MessageType("com.late4dtrain.dinner.ready.v1")]
    public record DinnerIsReady(Guid DinnerId) : IEvent
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record DinnerIsReadyLate(Guid DinnerId) : DinnerIsReady(DinnerId);

    public sealed record DinnerIsReadyV2(Guid DinnerId) : IEvent
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record DinnerCancelled(Guid DinnerId) : IEvent
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record HTTPDinnerRequested(Guid DinnerId) : ICommand
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record Envelope<TMessage>(TMessage Message) : IEvent
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public static class Orders
    {
        public sealed record Created(Guid OrderId) : IEvent
        {
            public Guid CorrelationId { get; set; } = Guid.NewGuid();
        }
    }

    public static class Invoices
    {
        public sealed record Created(Guid InvoiceId) : IEvent
        {
            public Guid CorrelationId { get; set; } = Guid.NewGuid();
        }
    }
}
