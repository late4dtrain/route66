using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class ReceivedMessageProcessorFixture
{
    private readonly InMemoryDistributedCache _cache = new();
    private readonly ConcurrentQueue<(string Handler, object Message, string MessageId, string CorrelationId, string? CausationId)> _handled = new();
    private ReceivedMessageProcessor? _processor;
    private ReceiveResult? _result;
    private Func<Task>? _processAction;

    public void GivenAProcessorThatReceivesPlaceOrderAndOrderPlaced()
    {
        SetUpProcessor(new SystemTextJsonMessageSerializer());
    }

    public void GivenASerializerReturningInvalidData(bool returnsNull)
    {
        SetUpProcessor(new InvalidSerializer(returnsNull));
    }

    public void GivenASerializerUnableToWriteARejection()
    {
        SetUpProcessor(new UnwritableReplySerializer());
    }

    public void WhenProcessingAPermanentlyRejectedQuery()
    {
        _result = Process(CloudEvent("com.late4dtrain.order.get.v1", "application/json", "{}"));
    }

    public void ThenNoReplyShouldBeAttached()
    {
        _result!.Answer.Should().BeNull();
    }

    private void SetUpProcessor(IMessageSerializer serializer)
    {
        var services = new ServiceCollection();
        services.AddSingleton(_handled);
        services.AddSingleton<IDistributedCache>(_cache);
        services.AddTransient<ICommandHandler<PlaceOrder>, PlaceOrderHandler>();
        services.AddTransient<IEventHandler<OrderPlaced>, OrderPlacedEmailHandler>();
        services.AddTransient<IEventHandler<OrderPlaced>, OrderPlacedStockHandler>();
        services.AddTransient<IQueryHandler<GetOrder, Guid>, GetOrderHandler>();
        services.AddRoute66(options => options.RememberHandledMessages(TimeSpan.FromHours(1)));
        var serviceProvider = services.BuildServiceProvider();

        _processor = new ReceivedMessageProcessor(
            new Dictionary<string, Type>
            {
                ["com.late4dtrain.order.place.v1"] = typeof(PlaceOrder),
                ["com.late4dtrain.order.placed.v1"] = typeof(OrderPlaced),
                ["com.late4dtrain.order.placed.online.v1"] = typeof(OnlineOrderPlaced),
                ["com.late4dtrain.order.get.v1"] = typeof(GetOrder)
            },
            serializer,
            serviceProvider.GetRequiredService<HandlerRunner>(),
            serviceProvider.GetRequiredService<IHandledMessageStore>());
    }

    public void WhenProcessingAPlaceOrderCloudEvent(string contentType)
    {
        _result = Process(CloudEvent("com.late4dtrain.order.place.v1", contentType, """{"OrderId":"4f7e1a52-2a6b-4bb7-9a83-0d0b8d1c2f10","Refuse":false}"""));
    }

    public void WhenProcessingAnOrderPlacedCloudEvent()
    {
        _result = Process(CloudEvent("com.late4dtrain.order.placed.v1", "application/json", """{"OrderId":"4f7e1a52-2a6b-4bb7-9a83-0d0b8d1c2f10"}"""));
    }

    public void WhenProcessingAnOnlineOrder(string operation)
    {
        _result = Process(CloudEvent($"com.late4dtrain.order.{operation}.v1", "application/json",
            """{"$type":"online","OrderId":"4f7e1a52-2a6b-4bb7-9a83-0d0b8d1c2f10"}"""));
    }

    public void WhenProcessingAnEventWithNoSubscribers()
    {
        _result = Process(CloudEvent("com.late4dtrain.order.placed.online.v1", "application/json",
            """{"OrderId":"4f7e1a52-2a6b-4bb7-9a83-0d0b8d1c2f10"}"""));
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

    public void ThenBothSubscribersShouldReceiveTheOnlineOrder()
    {
        _handled.Select(item => item.Handler).Should().Equal(nameof(OrderPlacedEmailHandler), nameof(OrderPlacedStockHandler));
        _handled.Should().AllSatisfy(item => item.Message.Should().BeOfType<OnlineOrderPlaced>());
        _cache.Entries.Should().ContainSingle();
    }

    public void ThenTheCommandHandlerShouldReceiveTheOnlineOrder()
    {
        var handled = _handled.Should().ContainSingle().Subject;
        handled.Handler.Should().Be(nameof(PlaceOrderHandler));
        handled.Message.Should().BeOfType<PlaceOnlineOrder>();
    }

    public void ThenTheQueryShouldReturnTheOnlineOrderId()
    {
        var answer = _result!.Answer!;
        answer.Type.Should().Be("com.late4dtrain.order.get.v1.answered");
        JsonSerializer.Deserialize<Guid>(answer.Data.Span).Should().Be(Guid.Parse("4f7e1a52-2a6b-4bb7-9a83-0d0b8d1c2f10"));
    }

    public void ThenItShouldBeRejectedWithoutRememberingIt(string operation)
    {
        _result!.IsHandled.Should().BeFalse();
        _result.RejectionReason.Should().Contain("serializer returned");
        _cache.Entries.Should().BeEmpty();
        if (operation == "get")
        {
            var answer = _result.Answer!;
            answer.Type.Should().Be("com.late4dtrain.order.get.v1.failed");
            JsonSerializer.Deserialize<QueryFailure>(answer.Data.Span)!.ErrorType.Should().Be(QueryAnswers.RejectedErrorType);
        }
        else
        {
            _result.Answer.Should().BeNull();
        }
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

    [JsonDerivedType(typeof(PlaceOnlineOrder), "online")]
    public record PlaceOrder(Guid OrderId, bool Refuse, bool DeadLetter = false) : ICommand;

    public sealed record PlaceOnlineOrder(Guid OrderId) : PlaceOrder(OrderId, false);

    [JsonDerivedType(typeof(OnlineOrderPlaced), "online")]
    public record OrderPlaced(Guid OrderId) : IEvent;

    public sealed record OnlineOrderPlaced(Guid OrderId) : OrderPlaced(OrderId);

    [JsonDerivedType(typeof(GetOnlineOrder), "online")]
    public record GetOrder(Guid OrderId) : IQuery<Guid>;

    public sealed record GetOnlineOrder(Guid OrderId) : GetOrder(OrderId);

    public sealed class GetOrderHandler : IQueryHandler<GetOrder, Guid>
    {
        public Task<Guid> HandleAsync(IQueryContext<GetOrder> context, CancellationToken cancellationToken = default)
        {
            if (context.Query.OrderId == Guid.Empty)
            {
                throw new DeadLetterMessageException("Missing order ID.");
            }

            return Task.FromResult(context.Query is GetOnlineOrder online ? online.OrderId : Guid.Empty);
        }
    }

    private sealed class UnwritableReplySerializer : IMessageSerializer
    {
        public string ContentType => "application/json";

        public Task<string> SerializeAsync<T>(T message, CancellationToken cancellationToken)
            => throw new JsonException("Cannot serialize the reply.");

        public Task<object> DeserializeAsync(ReadOnlyMemory<byte> data, Type messageType, CancellationToken cancellationToken)
            => new SystemTextJsonMessageSerializer().DeserializeAsync(data, messageType, cancellationToken);
    }

    private sealed class InvalidSerializer(bool returnsNull) : IMessageSerializer
    {
        public string ContentType => "application/json";

        public Task<string> SerializeAsync<T>(T message, CancellationToken cancellationToken)
            => Task.FromResult(JsonSerializer.Serialize(message));

        public Task<object> DeserializeAsync(ReadOnlyMemory<byte> data, Type messageType, CancellationToken cancellationToken)
        {
            object other = messageType == typeof(PlaceOrder)
                ? new OrderPlaced(Guid.Empty)
                : new PlaceOrder(Guid.Empty, false);
            return Task.FromResult(returnsNull ? null! : other);
        }
    }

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
