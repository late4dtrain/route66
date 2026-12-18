using System.Text;
using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Late4dTrain.Route66.Core.Tests;

public class EventMetadataTests
{
    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void EventAttributesCannotReplaceAnExistingSendIdentityOrStartAConversation(bool replay, Guid id)
    {
        var saved = new MessageMetadata(id.ToString(), "conversation", "cause");
        using var identity = replay ? MessageScope.BeginSendingAs(saved) : null;
        using var attributes = MessageScope.BeginEvent(new EventMetadata(subject: "orders"));
        var first = MessageMetadata.ForNewMessage();
        first.Event.Subject.ShouldBe("orders");
        if (replay)
        {
            first.MessageId.ShouldBe(saved.MessageId);
            first.CorrelationId.ShouldBe(saved.CorrelationId);
            first.CausationId.ShouldBe(saved.CausationId);
        }
        else
        {
            first.CorrelationId.ShouldBe(first.MessageId);
            var second = MessageMetadata.ForNewMessage();
            second.CorrelationId.ShouldBe(second.MessageId);
            second.MessageId.ShouldNotBe(first.MessageId);
        }
    }

    [Theory]
    [AutoData]
    public void MetadataSavedByAnExistingCustomTransportStillDeserializes(Guid id)
    {
        var document = JsonSerializer.Serialize(new { MessageId = id.ToString(), CorrelationId = "conversation", CausationId = "parent" });
        var metadata = JsonSerializer.Deserialize<MessageMetadata>(document).ShouldNotBeNull();
        metadata.MessageId.ShouldBe(id.ToString());
        metadata.CorrelationId.ShouldBe("conversation");
        metadata.CausationId.ShouldBe("parent");
        metadata.Event.OccurredAt.ShouldBeNull();
    }

    [Theory]
    [InlineData("source")]
    [InlineData("id")]
    [InlineData("endpoint")]
    public void AReceiptKeyCannotCollapseDistinctInvalidUnicodeFields(string field)
    {
        var invalid = "\ud800";
        Assert.Throws<ArgumentException>(() => DeliveryIdentity.ForBroker(
            field == "source" ? invalid : "urn:test", field == "id" ? invalid : "42", field == "endpoint" ? invalid : "board"));
    }

    [Theory]
    [InlineData("source")]
    [InlineData("id")]
    [InlineData("traceparent")]
    [InlineData("endpoint")]
    [InlineData("Mixed")]
    [InlineData("a-name")]
    [InlineData("streamkey")]
    public void UnsafeExtensionNamesAreRejected(string key) =>
        Assert.Throws<ArgumentException>(() => new EventMetadata(extensions: new Dictionary<string, string> { [key] = "value" }));

    [Theory]
    [InlineData("cloudEvents_source", "bytes")]
    [InlineData("cloudEvents_source", "nested")]
    [InlineData("cloudEvents_id", "nested")]
    [InlineData("cloudEvents_id", "surrogate")]
    [InlineData("cloudEvents_id", "bytes")]
    [InlineData("cloudEvents_id", "blank")]
    [InlineData("cloudEvents_correlationid", "blank")]
    [InlineData("cloudEvents:correlationid", "surrogate")]
    [InlineData("cloudEvents:correlationid", "nested")]
    [InlineData("cloudEvents_correlationid", "null")]
    [InlineData("cloudEvents_causationid", "control")]
    [InlineData("cloudEvents:causationid", "bytes")]
    [InlineData("cloudEvents_colour", "bytes")]
    [InlineData("cloudEvents_colour", "nested")]
    [InlineData("cloudEvents_sequence", "negative")]
    [InlineData("cloudEvents_endpoint", "select")]
    [InlineData("cloudEvents:source", "duplicate")]
    [InlineData("cloudEvents_tenant", "large")]
    public void InvalidHeadersCannotChangeRoutingOrAliasAProducer(string key, string kind)
    {
        var fields = Fields();
        fields[key] = kind switch
        {
            "bytes" => new byte[] { 0x80 },
            "surrogate" => "\ud800",
            "blank" => "  ",
            "null" => null!,
            "control" => "orders\n",
            "nested" => new Dictionary<string, string>(),
            "negative" => "-1",
            "large" => new string('a', 4097),
            _ => "other"
        };
        AmqpCloudEventReader.TryRead(fields.GetValueOrDefault, "text/plain", null, default,
            out var reason, fields.Keys).ShouldBeNull();
        reason.ShouldNotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BrokerIdentityKeepsTheOriginalScalarRepresentation(bool numeric)
    {
        var fields = Fields();
        fields["cloudEvents_source"] = new Uri("urn:test");
        fields["cloudEvents_id"] = numeric ? (short)42 : Encoding.UTF8.GetBytes("42");
        var message = AmqpCloudEventReader.TryRead(fields.GetValueOrDefault, "text/plain", null, default,
            out var reason, fields.Keys).ShouldNotBeNull();
        reason.ShouldBeNull();
        message.Source.ShouldBe("urn:test");
        message.Id.ShouldBe("42");
    }

    private static Dictionary<string, object?> Fields() => new()
    {
        ["cloudEvents_type"] = "quantity.v1",
        ["cloudEvents_id"] = "42",
        ["cloudEvents_source"] = "urn:test",
        ["cloudEvents_tenant"] = Encoding.UTF8.GetBytes("one"),
        ["cloudEvents_channel"] = "board",
        ["cloudEvents_private"] = "discard"
    };

    [Theory]
    [InlineData("id")]
    [InlineData("correlation")]
    [InlineData("cause")]
    public async Task AnInvalidEnvelopeNeverReachesLookupOrRecovery(string field)
    {
        var handler = new Handler();
        await using var provider = Host(handler, false);
        var input = new MessageEnvelope(field == "id" ? " " : "42", "urn:test", "quantity.v1",
            DateTimeOffset.UtcNow, "text/plain", field == "correlation" ? " " : "group",
            field == "cause" ? " " : null, "5"u8.ToArray());
        var processor = Processor(provider);
        processor.IsRecoverable(input).ShouldBeFalse();
        (await processor.ProcessAsync(input)).IsHandled.ShouldBeFalse();
        provider.GetRequiredService<CacheProbe>().Lookups.ShouldBe(0);
        handler.Log.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NativeFallbackPreservesIdentifiersExactly(bool useNative)
    {
        const string id = "A\U0001F680e\u0301 ";
        var fields = Fields();
        if (useNative) fields.Remove("cloudEvents_id");
        else fields["cloudEvents_id"] = Encoding.UTF8.GetBytes(id);
        fields["cloudEvents:causationid"] = id;
        var result = AmqpCloudEventReader.TryRead(fields.GetValueOrDefault, "text/plain", useNative ? id : "other",
            default, out _, fields.Keys).ShouldNotBeNull();
        result.Id.ShouldBe(id);
        result.CorrelationId.ShouldBe(id);
        result.CausationId.ShouldBe(id);
        result.UsedNativeMessageId.ShouldBe(useNative);
    }

    [Theory]
    [AutoData]
    public async Task CancelledCacheLookupCannotAcknowledgeADuplicate(Guid id)
    {
        using var stop = new CancellationTokenSource();
        var handler = new Handler();
        await using var provider = Host(handler);
        var cache = provider.GetRequiredService<CacheProbe>();
        cache.OnHit = stop.Cancel;
        var input = new MessageEnvelope(id.ToString(), "urn:orders", "quantity.v1",
            DateTimeOffset.UtcNow, "text/plain", "group", null, "5"u8.ToArray());
        var failure = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            Processor(provider).ProcessAsync(input, stop.Token));
        failure.CancellationToken.ShouldBe(stop.Token);
        cache.Lookups.ShouldBe(1);
        handler.Log.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StrictModeRequiresACloudEventIdBeforeConsultingTheCache(bool strict)
    {
        var fields = Fields();
        fields.Remove("cloudEvents_id");
        var input = AmqpCloudEventReader.TryRead(fields.GetValueOrDefault, "text/plain", "native",
            "5"u8.ToArray(), out _, fields.Keys).ShouldNotBeNull();
        var handler = new Handler();
        await using var provider = Host(handler, strict);
        var result = await Processor(provider).ProcessAsync(input);
        provider.GetRequiredService<CacheProbe>().Lookups.ShouldBe(strict ? 0 : 1);
        result.IsHandled.ShouldBe(!strict);
        handler.Log.Count.ShouldBe(strict ? 0 : 2);
        if (!strict) handler.Input!.MessageId.ShouldBe("native");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChildKeepsOnlyApprovedFieldsAndHasItsOwnIdentity(bool supplyChildFields)
    {
        var fields = Fields();
        var input = AmqpCloudEventReader.TryRead(fields.GetValueOrDefault, "text/plain", null,
            "5"u8.ToArray(), out _, fields.Keys).ShouldNotBeNull();
        input.Event.OccurredAt.ShouldBeNull();
        var handler = new Handler { SupplyChildFields = supplyChildFields };
        await using var provider = Host(handler);
        var result = await Processor(provider).ProcessAsync(input);
        result.IsHandled.ShouldBeTrue();
        handler.Log.ShouldBe(new[] { "before", "handle" });
        handler.Input!.Event.Extensions.Keys.Order().ShouldBe(new[] { "channel", "tenant" });
        var child = handler.Child.ShouldNotBeNull();
        child.MessageId.ShouldNotBe("42");
        child.CausationId.ShouldBe("42");
        child.CorrelationId.ShouldBe("42");
        child.Event.Extensions.Single().ShouldBe(new KeyValuePair<string, string>("tenant", "one"));
        child.Event.Subject.ShouldBe(supplyChildFields ? "new" : null);
        child.Event.Sequence.ShouldBe(supplyChildFields ? 1L : null);
        var direct = new MessageMetadata("id", "conversation", null);
        direct.Event.OccurredAt.ShouldBeNull();
        direct.Source.ShouldBeNull();
        direct.Endpoint.ShouldBeNull();
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public async Task ScopedObserverFailureCannotRunTheHandlerOrReplaceCancellation(bool cancel, Guid id)
    {
        var handler = new Handler { Failure = cancel ? new OperationCanceledException(id.ToString()) : new IOException(id.ToString()) };
        await using var provider = Host(handler);
        var fields = Fields();
        var input = AmqpCloudEventReader.TryRead(fields.GetValueOrDefault, "text/plain", null,
            "4"u8.ToArray(), out _, fields.Keys).ShouldNotBeNull();
        var error = await Record.ExceptionAsync(() => Processor(provider).ProcessAsync(input));
        error.ShouldBeSameAs(handler.Failure);
        handler.Log.ShouldBe(new[] { "before" });
    }

    [Theory]
    [AutoData]
    public void MetadataIsImmutableAndUsesUtf8ByteLimits(Guid id)
    {
        var values = new Dictionary<string, string> { ["tenant"] = id.ToString() };
        var metadata = new EventMetadata(extensions: values);
        values.Clear();
        metadata.Extensions["tenant"].ShouldBe(id.ToString());
        Assert.Throws<ArgumentException>(() => new EventMetadata(streamKey: "key"));
        Assert.Throws<ArgumentException>(() => new EventMetadata(subject: new string('é', 257)));
        Assert.Throws<ArgumentException>(() => new EventMetadata(extensions:
            Enumerable.Range(0, 5).ToDictionary(i => $"n{i}", _ => new string('a', 1024))));
    }

    private static ServiceProvider Host(Handler handler, bool strict = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton(handler);
        services.AddSingleton<CacheProbe>();
        services.AddKeyedTransient<IEventHandler<Quantity>>("board", (_, _) => handler);
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:board");
            routes.RegisterEndpoint("board", [typeof(Quantity)]);
            routes.ObserveEvent<Quantity, Observer>("board");
            routes.EventContract<Quantity>("board", c =>
            {
                c.Convert("quantity.v1", input => new byte[] { (byte)(input.Span[0] - '0') });
                c.StrictIdentity = strict;
                c.MediaType("text/plain");
                c.Extension("tenant", propagate: true);
                c.Extension("channel");
                c.Validate(quantity => quantity.Count > 0);
            });
        });
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static ReceivedMessageProcessor Processor(IServiceProvider provider) =>
        new(provider.GetMessageTypesByName([typeof(Quantity)]), new BinarySerializer(), provider.GetRequiredService<HandlerRunner>(),
            provider.GetRequiredService<CacheProbe>(), null, null, null, [typeof(Quantity)], provider.GetEventEndpoint("board"));

    private sealed class CacheProbe : IHandledMessageStore
    {
        public int Lookups { get; private set; }
        public Action? OnHit { get; set; }
        public Task<bool> WasHandledAsync(string messageId, CancellationToken cancellationToken)
        {
            Lookups++;
            OnHit?.Invoke();
            return Task.FromResult(OnHit is not null);
        }
        public Task RememberAsync(string messageId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed record Quantity(int Count) : IEvent;
    private sealed class BinarySerializer : IMessageSerializer
    {
        public string ContentType => "application/octet-stream";
        public Task<string> SerializeAsync<T>(T message, CancellationToken token) => throw new NotSupportedException();
        public Task<object> DeserializeAsync(ReadOnlyMemory<byte> bytes, Type type, CancellationToken token) =>
            Task.FromResult<object>(new Quantity(bytes.Span[0]));
    }

    private sealed class Observer(Handler handler) : IEventObserver<Quantity>
    {
        public Task BeforeAsync(IMessageContext<Quantity> context, CancellationToken token)
        {
            handler.Log.Add("before");
            if (handler.Failure is not null) throw handler.Failure;
            return Task.CompletedTask;
        }
    }

    private sealed class Handler : IEventHandler<Quantity>
    {
        public bool SupplyChildFields { get; init; }
        public Exception? Failure { get; init; }
        public List<string> Log { get; } = new();
        public MessageMetadata? Child { get; private set; }
        public MessageMetadata? Input { get; private set; }

        public Task HandleAsync(IMessageContext<Quantity> context, CancellationToken token)
        {
            Log.Add("handle");
            Input = ((IMessageMetadataContext)context).Metadata;
            using var scope = SupplyChildFields
                ? MessageScope.BeginEvent(new EventMetadata(subject: "new", streamKey: "order", sequence: 1)) : null;
            Child = MessageMetadata.ForNewMessage();
            return Task.CompletedTask;
        }
    }
}
