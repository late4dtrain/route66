using System.Text;
using System.Text.Json;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recoverability;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Core.Tests;

public class ReceivedMessageRecoverabilityTests
{
    [Fact]
    public async Task BrokenClassifierRejectsOnceWithOriginalQueryFailure()
    {
        await using var app = new Receiver(_ => new IOException("offline"), RetryExhaustionAction.TransportDefault,
            _ => throw new InvalidOperationException("classifier"));
        var result = await app.ReceiveAsync("status");

        result.RejectionReason.Should().Be("offline");
        AssertFailedAnswer(result, typeof(IOException).FullName!, "offline");
        app.AssertAttempts(1);
    }

    [Fact]
    public async Task ZeroRetriesStillAppliesExhaustionOnTheFirstFailure()
    {
        await using var app = new Receiver(_ => new IOException("offline"), maxRetries: 0);
        var result = await app.ReceiveAsync("place");

        result.RejectionReason.Should().Be("offline");
        app.AssertAttempts(1);
        app.Operations.Should().Equal("lookup", "read", "handle");
    }

    [Fact]
    public async Task Query_AnswersAfterTwoRetriesInFreshScopesWithoutUsingTheDuplicateStore()
    {
        await using var app = new Receiver(attempt => attempt < 3 ? new IOException() : null);

        var result = await app.ReceiveAsync("status");

        result.IsHandled.Should().BeTrue();
        var answer = Assert.IsType<MessageEnvelope>(result.Answer);
        answer.Type.Should().Be("status.answered");
        answer.CausationId.Should().Be("delivery-1");
        answer.CorrelationId.Should().Be("conversation");
        JsonSerializer.Deserialize<string>(answer.Data.Span).Should().Be("ready");
        app.Operations.Should().Equal("read", "handle", "handle", "handle");
        app.AssertAttempts(3);
    }

    [Theory]
    [InlineData(RetryExhaustionAction.DeadLetter, false)]
    [InlineData(RetryExhaustionAction.TransportDefault, true)]
    public async Task Query_OnExhaustion_AnswersWithTheOriginalHandlerErrorAndAppliesSettlement(
        RetryExhaustionAction action, bool handled)
    {
        await using var app = new Receiver(attempt => new IOException($"Failure {attempt}"), action);

        var result = await app.ReceiveAsync("status");

        result.IsHandled.Should().Be(handled);
        result.RejectionReason.Should().Be(handled ? null : "Failure 3");
        AssertFailedAnswer(result, typeof(IOException).FullName!, "Failure 3");
        app.Operations.Should().Equal("read", "handle", "handle", "handle");
        app.AssertAttempts(3);
    }

    [Fact]
    public async Task Query_OutsideTheRetryPredicate_IsRejectedImmediatelyWithItsOriginalError()
    {
        await using var app = new Receiver(_ => new InvalidOperationException("Unknown order"),
            RetryExhaustionAction.TransportDefault, exception => exception is IOException);

        var result = await app.ReceiveAsync("status");

        result.RejectionReason.Should().Be("Unknown order");
        AssertFailedAnswer(result, typeof(InvalidOperationException).FullName!, "Unknown order");
        app.AssertAttempts(1);
    }

    [Fact]
    public async Task Query_ExplicitlyDeadLettered_IsNeverRetriedEvenWhenThePredicateAcceptsEverything()
    {
        await using var app = new Receiver(_ => new DeadLetterMessageException("Order expired"),
            RetryExhaustionAction.TransportDefault, _ => true);

        var result = await app.ReceiveAsync("status");

        result.RejectionReason.Should().Be("Order expired");
        AssertFailedAnswer(result, typeof(DeadLetterMessageException).FullName!, "Order expired");
        app.AssertAttempts(1);
    }

    [Theory]
    [InlineData("place")]
    [InlineData("placed")]
    public async Task SuccessfulRetry_RemembersTheDeliveryOnceAfterSuccessAndSkipsRedelivery(string type)
    {
        await using var app = new Receiver(attempt => attempt < 3 ? new IOException() : null);

        var result = await app.ReceiveAsync(type);
        var redelivery = await app.ReceiveAsync(type);

        result.IsHandled.Should().BeTrue();
        redelivery.IsHandled.Should().BeTrue();
        app.Operations.Should().Equal("lookup", "read", "handle", "handle", "handle", "remember", "lookup");
        app.AssertAttempts(3);
    }

    [Theory]
    [InlineData("place")]
    [InlineData("placed")]
    public async Task ExhaustedRetries_RejectWithoutRememberingTheFailedDelivery(string type)
    {
        await using var app = new Receiver(attempt => attempt <= 3 ? new IOException("Out of stock") : null);

        var result = await app.ReceiveAsync(type);

        result.RejectionReason.Should().Be("Out of stock");
        result.Answer.Should().BeNull();
        app.Operations.Should().Equal("lookup", "read", "handle", "handle", "handle");
        (await app.ReceiveAsync(type)).IsHandled.Should().BeTrue();
        app.AssertAttempts(4);
        app.Operations.Last().Should().Be("remember");
    }

    [Theory]
    [InlineData("place")]
    [InlineData("placed")]
    public async Task TransportDefault_PropagatesTheLastFailureForRedeliveryWithoutRememberingIt(string type)
    {
        await using var app = new Receiver(attempt => new IOException($"Failure {attempt}"),
            RetryExhaustionAction.TransportDefault);

        var failure = await Assert.ThrowsAsync<IOException>(() => app.ReceiveAsync(type));

        failure.Message.Should().Be("Failure 3");
        app.Operations.Should().Equal("lookup", "read", "handle", "handle", "handle");
        app.AssertAttempts(3);
    }

    [Theory]
    [InlineData("place")]
    [InlineData("placed")]
    [InlineData("status")]
    public async Task MalformedJson_IsRejectedAfterOneReadWithoutInvokingAHandler(string type)
    {
        await using var app = new Receiver(_ => null);

        var result = await app.ReceiveAsync(type, body: "{");

        result.IsHandled.Should().BeFalse();
        app.Operations.Should().Equal(type == "status" ? new[] { "read" } : new[] { "lookup", "read" });
        if (type == "status")
        {
            AssertFailedAnswer(result, QueryAnswers.RejectedErrorType, result.RejectionReason!);
        }
    }

    [Theory]
    [InlineData("place")]
    [InlineData("placed")]
    [InlineData("status")]
    public async Task CancellationDuringHandling_EscapesWithoutRetryingOrRememberingTheMessage(string type)
    {
        using var stopping = new CancellationTokenSource();
        await using var app = new Receiver(_ =>
        {
            stopping.Cancel();
            return new OperationCanceledException(stopping.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => app.ReceiveAsync(type, token: stopping.Token));

        app.AssertAttempts(1);
        app.Operations.Should().NotContain("remember");
    }

    private static void AssertFailedAnswer(ReceiveResult result, string errorType, string message)
    {
        var answer = Assert.IsType<MessageEnvelope>(result.Answer);
        answer.Type.Should().Be("status.failed");
        answer.CausationId.Should().Be("delivery-1");
        answer.CorrelationId.Should().Be("conversation");
        var failure = JsonSerializer.Deserialize<QueryFailure>(answer.Data.Span)!;
        failure.ErrorType.Should().Be(errorType);
        failure.Message.Should().Be(message);
    }

    public sealed record Place : ICommand;
    public sealed record Placed : IEvent;
    public sealed record Status : IQuery<string>;

    private sealed class Receiver : IAsyncDisposable, IHandledMessageStore, IMessageSerializer
    {
        private readonly SystemTextJsonMessageSerializer _serializer = new();
        private readonly HashSet<string> _remembered = new();
        private readonly ServiceProvider _services;
        private readonly ReceivedMessageProcessor _processor;
        private readonly Func<int, Exception?> _failure;
        private readonly List<Handler> _attempts = new();

        public List<string> Operations { get; } = new();
        public string ContentType => _serializer.ContentType;

        public Receiver(Func<int, Exception?> failure, RetryExhaustionAction action = RetryExhaustionAction.DeadLetter,
            Func<Exception, bool>? shouldRetry = null, int maxRetries = 2)
        {
            _failure = failure;
            var services = new ServiceCollection();
            services.AddSingleton(this);
            services.AddScoped<ICommandHandler<Place>, Handler>();
            services.AddScoped<IEventHandler<Placed>, Handler>();
            services.AddScoped<IQueryHandler<Status, string>, Handler>();
            services.AddRoute66(routes => routes.UseRecoverability(options =>
            {
                options.MaxRetries = maxRetries;
                options.InitialDelay = TimeSpan.Zero;
                options.ShouldRetry = shouldRetry;
                options.OnExhaustion = action;
            }));
            _services = services.BuildServiceProvider(validateScopes: true);
            _processor = new ReceivedMessageProcessor(
                new Dictionary<string, Type> { ["place"] = typeof(Place), ["placed"] = typeof(Placed), ["status"] = typeof(Status) },
                this, _services.GetRequiredService<HandlerRunner>(), this);
        }

        public Task<ReceiveResult> ReceiveAsync(string type, string body = "{}", CancellationToken token = default) =>
            _processor.ProcessAsync(new MessageEnvelope("delivery-1", "urn:shop", type, DateTimeOffset.UtcNow,
                ContentType, "conversation", "parent", Encoding.UTF8.GetBytes(body)), token);

        public Task<object> DeserializeAsync(ReadOnlyMemory<byte> data, Type messageType, CancellationToken token)
        {
            Operations.Add("read");
            return _serializer.DeserializeAsync(data, messageType, token);
        }

        public Task<string> SerializeAsync<T>(T message, CancellationToken token) =>
            _serializer.SerializeAsync(message, token);

        public Task<bool> WasHandledAsync(string messageId, CancellationToken token)
        {
            Operations.Add("lookup");
            return Task.FromResult(_remembered.Contains(messageId));
        }

        public Task RememberAsync(string messageId, CancellationToken token)
        {
            Operations.Add("remember");
            _remembered.Add(messageId);
            return Task.CompletedTask;
        }

        public void AssertAttempts(int expected)
        {
            _attempts.Should().HaveCount(expected).And.OnlyHaveUniqueItems();
            _attempts.Should().AllSatisfy(handler =>
            {
                handler.MessageId.Should().Be("delivery-1");
                handler.Disposed.Should().BeTrue();
            });
        }

        public ValueTask DisposeAsync() => _services.DisposeAsync();

        private sealed class Handler(Receiver receiver) :
            ICommandHandler<Place>, IEventHandler<Placed>, IQueryHandler<Status, string>, IDisposable
        {
            public string? MessageId { get; private set; }
            public bool Disposed { get; private set; }

            public Task HandleAsync(IMessageContext<Place> context, CancellationToken token) => HandleAsync(context.MessageId);
            public Task HandleAsync(IMessageContext<Placed> context, CancellationToken token) => HandleAsync(context.MessageId);
            public Task<string> HandleAsync(IQueryContext<Status> context, CancellationToken token) => HandleAsync(context.MessageId);

            private async Task<string> HandleAsync(string messageId)
            {
                MessageId = messageId;
                receiver.Operations.Add("handle");
                receiver._attempts.Add(this);
                await Task.Yield();
                if (receiver._failure(receiver._attempts.Count) is { } failure)
                {
                    throw failure;
                }

                return "ready";
            }

            public void Dispose() => Disposed = true;
        }
    }
}
