using System.Text;
using System.Text.Json;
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
using Shouldly;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class ReceivedMessageRecoverabilityFixture
{
    private Receiver _receiver = null!;
    private ReceiveResult _result = null!;
    private Exception _failure = null!;

    public void GivenAnOfflineQueryAndABrokenClassifier()
    {
        _failure = new IOException("offline");
        _receiver = new Receiver(_ => _failure, RetryExhaustionAction.TransportDefault,
            _ => throw new InvalidOperationException("classifier"));
    }

    public void GivenACommandWithNoRetries()
    {
        _failure = new IOException("offline");
        _receiver = new Receiver(_ => _failure, maxRetries: 0);
    }

    public void GivenAQueryThatFailsTwice() =>
        _receiver = new Receiver(attempt => attempt < 3 ? new IOException() : null);

    public void GivenAQueryOutsideTheRetryPredicate()
    {
        _failure = new InvalidOperationException("Unknown order");
        _receiver = new Receiver(_ => _failure, RetryExhaustionAction.TransportDefault, exception => exception is IOException);
    }

    public void GivenARejectionDespiteAnAcceptingRetryPredicate()
    {
        _failure = new DeadLetterMessageException("Order expired");
        _receiver = new Receiver(_ => _failure, RetryExhaustionAction.TransportDefault, _ => true);
    }

    public Task WhenReceivingTheQuery() => ReceiveAsync("status");

    public Task WhenReceivingTheCommand() => ReceiveAsync("place");

    private async Task ReceiveAsync(string type)
    {
        await using var receiver = _receiver;
        _result = await receiver.ReceiveAsync(type);
    }

    public void ThenTheQueryIsRejectedWithItsOriginalFailure()
    {
        _result.IsHandled.ShouldBeFalse();
        _result.RejectionReason.ShouldBe(_failure.Message);
        AssertFailedAnswer(_result, _failure.GetType().FullName!, _failure.Message);
    }

    public void ThenTheCommandIsRejectedWithoutRememberingIt()
    {
        _result.RejectionReason.ShouldBe(_failure.Message);
        _receiver.Operations.ShouldBe(new[] { "lookup", "read", "handle" });
    }

    public void ThenTheQueryReturnsItsCorrelatedAnswer()
    {
        _result.IsHandled.ShouldBeTrue();
        var answer = _result.Answer.ShouldBeOfType<MessageEnvelope>();
        answer.Type.ShouldBe("status.answered");
        answer.CausationId.ShouldBe("delivery-1");
        answer.CorrelationId.ShouldBe("conversation");
        JsonSerializer.Deserialize<string>(answer.Data.Span).ShouldBe("ready");
    }

    public void AndTheQueryBypassedDuplicateDetection() =>
        _receiver.Operations.ShouldBe(new[] { "read", "handle", "handle", "handle" });

    public void AndFreshAttemptsWereDisposed(int count) => _receiver.AssertAttempts(count);

    internal static void AssertFailedAnswer(ReceiveResult result, string errorType, string message)
    {
        var answer = result.Answer.ShouldBeOfType<MessageEnvelope>();
        answer.Type.ShouldBe("status.failed");
        answer.CausationId.ShouldBe("delivery-1");
        answer.CorrelationId.ShouldBe("conversation");
        var failure = JsonSerializer.Deserialize<QueryFailure>(answer.Data.Span)!;
        failure.ErrorType.ShouldBe(errorType);
        failure.Message.ShouldBe(message);
    }

    public sealed record Place : ICommand;
    public sealed record Placed : IEvent;
    public sealed record Status : IQuery<string>;

    internal sealed class Receiver : IAsyncDisposable, IHandledMessageStore, IMessageSerializer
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
            _attempts.Count.ShouldBe(expected);
            _attempts.ShouldBeUnique();
            _attempts.ShouldAllBe(handler => handler.MessageId == "delivery-1" && handler.Disposed);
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
