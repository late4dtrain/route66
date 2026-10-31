using System.Collections.Concurrent;
using System.Text;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class ReceivedMessageProcessorFixture
{
    private readonly ConcurrentQueue<(string Handler, object Message, string MessageId, string CorrelationId, string? CausationId)> _handled = new();
    private ReceivedMessageProcessor? _processor;
    private ReceiveResult? _result;
    private Func<Task>? _processAction;

    public void GivenAProcessorThatReceivesPlaceOrderAndOrderPlaced()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_handled);
        services.AddTransient<ICommandHandler<PlaceOrder>, PlaceOrderHandler>();
        services.AddTransient<IEventHandler<OrderPlaced>, OrderPlacedEmailHandler>();
        services.AddTransient<IEventHandler<OrderPlaced>, OrderPlacedStockHandler>();
        services.AddRoute66(_ => { });
        var serviceProvider = services.BuildServiceProvider();

        _processor = new ReceivedMessageProcessor(
            new Dictionary<string, Type>
            {
                ["com.late4dtrain.order.place.v1"] = typeof(PlaceOrder),
                ["com.late4dtrain.order.placed.v1"] = typeof(OrderPlaced)
            },
            new SystemTextJsonMessageSerializer(),
            serviceProvider.GetRequiredService<HandlerRunner>());
    }

    public void WhenProcessingAPlaceOrderCloudEvent(string contentType)
    {
        _result = Process(CloudEvent("com.late4dtrain.order.place.v1", contentType, """{"OrderId":"4f7e1a52-2a6b-4bb7-9a83-0d0b8d1c2f10","Refuse":false}"""));
    }

    public void WhenProcessingAnOrderPlacedCloudEvent()
    {
        _result = Process(CloudEvent("com.late4dtrain.order.placed.v1", "application/json", """{"OrderId":"4f7e1a52-2a6b-4bb7-9a83-0d0b8d1c2f10"}"""));
    }

    public void WhenProcessingACloudEventOfAnUnknownType()
    {
        _result = Process(CloudEvent("com.late4dtrain.unknown", "application/json", "{}"));
    }

    public void WhenProcessingAPlaceOrderCloudEventWithBrokenData()
    {
        _result = Process(CloudEvent("com.late4dtrain.order.place.v1", "application/json", "{ not json"));
    }

    public void WhenProcessingAPlaceOrderThatItsHandlerRefuses()
    {
        var processor = _processor!;
        _processAction = () => processor.ProcessAsync(CloudEvent("com.late4dtrain.order.place.v1", "application/json", """{"OrderId":"4f7e1a52-2a6b-4bb7-9a83-0d0b8d1c2f10","Refuse":true}"""));
    }

    public void WhenProcessingAPlaceOrderThatItsHandlerPermanentlyRejects()
    {
        _result = Process(CloudEvent("com.late4dtrain.order.place.v1", "application/json", """{"OrderId":"4f7e1a52-2a6b-4bb7-9a83-0d0b8d1c2f10","Refuse":false,"DeadLetter":true}"""));
    }

    public void ThenItShouldBeHandled()
    {
        _result.Should().NotBeNull();

        _result!.IsHandled.Should().BeTrue();
        _result.RejectionReason.Should().BeNull();
    }

    public void ThenItShouldBeRejectedBecause(string reason)
    {
        _result.Should().NotBeNull();

        _result!.IsHandled.Should().BeFalse();
        _result.RejectionReason.Should().Be(reason);
    }

    public void ThenItShouldBeRejectedBecauseItsDataCantBeRead()
    {
        _result.Should().NotBeNull();

        _result!.IsHandled.Should().BeFalse();
        _result.RejectionReason.Should().StartWith($"The data couldn't be read as {typeof(PlaceOrder).FullName}:");
    }

    public void ThenThePlaceOrderHandlerShouldHaveRunWithTheIdsItArrivedWith()
    {
        var handled = _handled.Should().ContainSingle().Subject;

        handled.Handler.Should().Be(nameof(PlaceOrderHandler));
        handled.Message.Should().Be(new PlaceOrder(Guid.Parse("4f7e1a52-2a6b-4bb7-9a83-0d0b8d1c2f10"), false));
        handled.MessageId.Should().Be("received-id");
        handled.CorrelationId.Should().Be("conversation-id");
        handled.CausationId.Should().Be("cause-id");
    }

    public void ThenBothOrderPlacedHandlersShouldHaveRun()
    {
        _handled.Select(handled => handled.Handler).Should().BeEquivalentTo(nameof(OrderPlacedEmailHandler), nameof(OrderPlacedStockHandler));
    }

    public void ThenNoHandlerShouldHaveRun()
    {
        _handled.Should().BeEmpty();
    }

    public void ThenProcessingShouldThrowTheHandlersException()
    {
        _processAction.Should().NotBeNull();

        _processAction!.Should().ThrowAsync<InvalidOperationException>().WithMessage("Out of stock.").GetAwaiter().GetResult();
    }

    private ReceiveResult Process(MessageEnvelope envelope)
    {
        return _processor!.ProcessAsync(envelope).GetAwaiter().GetResult();
    }

    private static MessageEnvelope CloudEvent(string type, string contentType, string json)
    {
        return new MessageEnvelope(
            "received-id",
            "https://late4dtrain.com/orders",
            type,
            DateTimeOffset.UtcNow,
            contentType,
            "conversation-id",
            "cause-id",
            Encoding.UTF8.GetBytes(json));
    }

    public sealed record PlaceOrder(Guid OrderId, bool Refuse, bool DeadLetter = false) : ICommand;

    public sealed record OrderPlaced(Guid OrderId) : IEvent;

    public sealed class PlaceOrderHandler : ICommandHandler<PlaceOrder>
    {
        private readonly ConcurrentQueue<(string, object, string, string, string?)> _handled;

        public PlaceOrderHandler(ConcurrentQueue<(string, object, string, string, string?)> handled)
        {
            _handled = handled;
        }

        public Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken cancellationToken = default)
        {
            if (context.Message.DeadLetter)
            {
                throw new DeadLetterMessageException("This order can no longer be accepted.");
            }

            if (context.Message.Refuse)
            {
                throw new InvalidOperationException("Out of stock.");
            }

            _handled.Enqueue((nameof(PlaceOrderHandler), context.Message, context.MessageId, context.CorrelationId, context.CausationId));
            return Task.CompletedTask;
        }
    }

    public sealed class OrderPlacedEmailHandler : IEventHandler<OrderPlaced>
    {
        private readonly ConcurrentQueue<(string, object, string, string, string?)> _handled;

        public OrderPlacedEmailHandler(ConcurrentQueue<(string, object, string, string, string?)> handled)
        {
            _handled = handled;
        }

        public Task HandleAsync(IMessageContext<OrderPlaced> context, CancellationToken cancellationToken = default)
        {
            _handled.Enqueue((nameof(OrderPlacedEmailHandler), context.Message, context.MessageId, context.CorrelationId, context.CausationId));
            return Task.CompletedTask;
        }
    }

    public sealed class OrderPlacedStockHandler : IEventHandler<OrderPlaced>
    {
        private readonly ConcurrentQueue<(string, object, string, string, string?)> _handled;

        public OrderPlacedStockHandler(ConcurrentQueue<(string, object, string, string, string?)> handled)
        {
            _handled = handled;
        }

        public Task HandleAsync(IMessageContext<OrderPlaced> context, CancellationToken cancellationToken = default)
        {
            _handled.Enqueue((nameof(OrderPlacedStockHandler), context.Message, context.MessageId, context.CorrelationId, context.CausationId));
            return Task.CompletedTask;
        }
    }
}
