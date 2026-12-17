using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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
using Shouldly;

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
        _result!.Answer.ShouldBeNull();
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
        _result.ShouldNotBeNull();

        _result!.IsHandled.ShouldBeTrue();
        _result.RejectionReason.ShouldBeNull();
    }

    public void ThenItShouldBeRejectedBecause(string reason)
    {
        _result.ShouldNotBeNull();

        _result!.IsHandled.ShouldBeFalse();
        _result.RejectionReason.ShouldBe(reason);
    }

    public void ThenItShouldBeRejectedBecauseItsDataCantBeRead()
    {
        _result.ShouldNotBeNull();

        _result!.IsHandled.ShouldBeFalse();
        _result.RejectionReason.ShouldStartWith($"The data couldn't be read as {typeof(PlaceOrder).FullName}:", Case.Sensitive);
    }

    public void ThenThePlaceOrderHandlerShouldHaveRunWithTheIdsItArrivedWith()
    {
        var handled = _handled.ShouldHaveSingleItem();

        handled.Handler.ShouldBe(nameof(PlaceOrderHandler));
        handled.Message.ShouldBe(new PlaceOrder(Guid.Parse("4f7e1a52-2a6b-4bb7-9a83-0d0b8d1c2f10"), false));
        handled.MessageId.ShouldBe("received-id");
        handled.CorrelationId.ShouldBe("conversation-id");
        handled.CausationId.ShouldBe("cause-id");
    }

    public void ThenBothOrderPlacedHandlersShouldHaveRun()
    {
        _handled.Select(handled => handled.Handler).ShouldBe(new[] { nameof(OrderPlacedEmailHandler), nameof(OrderPlacedStockHandler) }, ignoreOrder: true);
    }

    public void ThenBothSubscribersShouldReceiveTheOnlineOrder()
    {
        _handled.Select(item => item.Handler).ShouldBe(new[] { nameof(OrderPlacedEmailHandler), nameof(OrderPlacedStockHandler) });
        foreach (var item in _handled)
        {
            item.Message.ShouldBeOfType<OnlineOrderPlaced>();
        }
        _cache.Entries.ShouldHaveSingleItem();
    }

    public void ThenTheCommandHandlerShouldReceiveTheOnlineOrder()
    {
        var handled = _handled.ShouldHaveSingleItem();
        handled.Handler.ShouldBe(nameof(PlaceOrderHandler));
        handled.Message.ShouldBeOfType<PlaceOnlineOrder>();
    }

    public void ThenTheQueryShouldReturnTheOnlineOrderId()
    {
        var answer = _result!.Answer!;
        answer.Type.ShouldBe("com.late4dtrain.order.get.v1.answered");
        JsonSerializer.Deserialize<Guid>(answer.Data.Span).ShouldBe(Guid.Parse("4f7e1a52-2a6b-4bb7-9a83-0d0b8d1c2f10"));
    }

    public void ThenItShouldBeRejectedWithoutRememberingIt(string operation)
    {
        _result!.IsHandled.ShouldBeFalse();
        _result.RejectionReason.ShouldNotBeNull().ShouldContain("serializer returned", Case.Sensitive);
        _cache.Entries.ShouldBeEmpty();
        if (operation == "get")
        {
            var answer = _result.Answer!;
            answer.Type.ShouldBe("com.late4dtrain.order.get.v1.failed");
            JsonSerializer.Deserialize<QueryFailure>(answer.Data.Span)!.ErrorType.ShouldBe(QueryAnswers.RejectedErrorType);
        }
        else
        {
            _result.Answer.ShouldBeNull();
        }
    }

    public void ThenNoHandlerShouldHaveRun()
    {
        _handled.ShouldBeEmpty();
    }

    public void ThenProcessingShouldThrowTheHandlersException()
    {
        _processAction.ShouldNotBeNull();

        _processAction!.ShouldThrowAsync<InvalidOperationException>().GetAwaiter().GetResult().Message.ShouldBe("Out of stock.");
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
