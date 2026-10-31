using System.Text;
using System.Text.Json;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class QueryAnsweringFixture
{
    private const string GetDinnerType = "com.late4dtrain.dinner.get.v1";
    private const string CookDinnerType = "com.late4dtrain.dinner.cook.v1";
    private const string Source = "https://late4dtrain.com/kitchen";
    private static readonly Guid DinnerId = Guid.Parse("8a1d2c3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d");

    private readonly Asked _asked = new();
    private readonly InMemoryDistributedCache _cache = new();
    private readonly FakeLogger<ReceivedMessageProcessor> _logger = new();
    private readonly List<ReceiveResult> _results = new();
    private ReceivedMessageProcessor? _application;
    private MessageEnvelope? _query;

    public void GivenAnApplicationThatAnswersGetDinner()
    {
        _application = BuildApplication(rememberHandledMessages: false);
    }

    public void GivenAnApplicationThatAnswersGetDinnerAndRemembersHandledMessages()
    {
        _application = BuildApplication(rememberHandledMessages: true);
    }

    // Any check or remembering would then log a warning: 1004 or 1005.
    public void GivenItsCacheFailsWheneverItIsUsed()
    {
        _cache.FailWith = new InvalidOperationException("The cache is down.");
    }

    public void WhenGetDinnerArrives()
    {
        Deliver(GetDinnerType, $$"""{"DinnerId":"{{DinnerId}}","KitchenClosed":false}""");
    }

    public void WhenGetDinnerArrivesTwice()
    {
        WhenGetDinnerArrives();
        WhenGetDinnerArrives();
    }

    public void WhenGetDinnerArrivesForADinnerThatDoesntExist()
    {
        Deliver(GetDinnerType, $$"""{"DinnerId":"{{Guid.Empty}}","KitchenClosed":false}""");
    }

    public void WhenGetDinnerArrivesWhileTheKitchenIsClosed()
    {
        Deliver(GetDinnerType, $$"""{"DinnerId":"{{DinnerId}}","KitchenClosed":true}""");
    }

    public void WhenGetDinnerArrivesAndItsHandlerRequestsDeadLetter()
    {
        Deliver(GetDinnerType, $$"""{"DinnerId":"{{DinnerId}}","KitchenClosed":false,"DeadLetter":true}""");
    }

    public void WhenGetDinnerArrivesWithDataThatIsntJson()
    {
        Deliver(GetDinnerType, "not json");
    }

    public void WhenAMessageOfAnotherTypeArrives()
    {
        Deliver("com.late4dtrain.dinner.unknown.v1", "{}");
    }

    public void WhenACookDinnerArrivesWithDataThatIsntJson()
    {
        Deliver(CookDinnerType, "not json");
    }

    public void ThenItsHandlerShouldHaveRunInTheAskersConversation()
    {
        var asked = _asked.Queries.Should().ContainSingle().Subject;

        asked.MessageId.Should().Be("query-message-1");
        asked.CorrelationId.Should().Be("conversation-from-request");
        asked.CausationId.Should().Be("askers-handled-message");
    }

    public void ThenTheAnswerShouldCarryTheDinner()
    {
        var answer = SingleAnswer();

        answer.Type.Should().Be(GetDinnerType + ".answered");
        answer.DataContentType.Should().Be("application/json");
        JsonSerializer.Deserialize<DinnerView>(answer.Data.Span).Should().Be(new DinnerView(DinnerId, "Risotto"));
    }

    public void ThenTheAnswerShouldBeCausedByTheQueryInItsConversation()
    {
        var answer = SingleAnswer();

        answer.CausationId.Should().Be("query-message-1");
        answer.CorrelationId.Should().Be("conversation-from-request");
        answer.Source.Should().Be(Source);
        answer.Id.Should().NotBe("query-message-1");
    }

    public void ThenTheAnswerShouldHaveNoData()
    {
        var answer = SingleAnswer();

        answer.Type.Should().Be(GetDinnerType + ".answered");
        answer.Data.IsEmpty.Should().BeTrue();
    }

    public void ThenTheAnswerShouldBeAFailure(string errorType, string message)
    {
        var answer = SingleAnswer();

        answer.Type.Should().Be(GetDinnerType + ".failed");
        answer.CausationId.Should().Be("query-message-1");
        var failure = JsonSerializer.Deserialize<QueryFailure>(answer.Data.Span)!;
        failure.ErrorType.Should().Be(errorType);
        failure.Message.Should().Be(message);
    }

    public void ThenTheFailureShouldBeLoggedAsAnError()
    {
        var record = _logger.Collector.GetSnapshot().Should().ContainSingle(log => log.Id.Id == 1006).Subject;

        record.Level.Should().Be(LogLevel.Error);
        record.Exception.Should().BeOfType<InvalidOperationException>();
        record.GetStructuredStateValue("MessageId").Should().Be("query-message-1");
    }

    public void ThenItShouldBeRejectedWithAFailedAnswer(string reason)
    {
        var result = _results.Should().ContainSingle().Subject;

        result.IsHandled.Should().BeFalse();
        result.RejectionReason.Should().Match(reason);
        result.Answer.Should().NotBeNull();
        result.Answer!.Type.Should().Be(_query!.Type + ".failed");
        var failure = JsonSerializer.Deserialize<QueryFailure>(result.Answer.Data.Span)!;
        failure.ErrorType.Should().Be(QueryAnswers.RejectedErrorType);
        failure.Message.Should().Be(result.RejectionReason);
    }

    public void ThenItShouldBeRejectedWithAFailedAnswerFrom(string errorType, string message)
    {
        var result = _results.Should().ContainSingle().Subject;

        result.IsHandled.Should().BeFalse();
        result.RejectionReason.Should().Be(message);
        result.Answer.Should().NotBeNull();
        result.Answer!.Type.Should().Be(_query!.Type + ".failed");
        var failure = JsonSerializer.Deserialize<QueryFailure>(result.Answer.Data.Span)!;
        failure.ErrorType.Should().Be(errorType);
        failure.Message.Should().Be(message);
    }

    public void ThenItShouldBeRejectedWithoutAnAnswer()
    {
        var result = _results.Should().ContainSingle().Subject;

        result.IsHandled.Should().BeFalse();
        result.Answer.Should().BeNull();
    }

    public void ThenBothDeliveriesShouldBeAnswered()
    {
        _asked.Queries.Should().HaveCount(2);
        _results.Should().HaveCount(2).And.AllSatisfy(result => result.Answer.Should().NotBeNull());
    }

    public void ThenTheHandledMessageStoreShouldNeverHaveBeenUsed()
    {
        _logger.Collector.GetSnapshot().Should().NotContain(log => log.Id.Id == 1004 || log.Id.Id == 1005);
        _cache.Entries.Should().BeEmpty();
    }

    private MessageEnvelope SingleAnswer()
    {
        var result = _results.Should().ContainSingle().Subject;
        result.IsHandled.Should().BeTrue();

        return result.Answer.Should().NotBeNull().And.Subject.As<MessageEnvelope>();
    }

    private ReceivedMessageProcessor BuildApplication(bool rememberHandledMessages)
    {
        var services = new ServiceCollection();
        services.AddSingleton(_asked);
        services.AddSingleton<IDistributedCache>(_cache);
        services.AddTransient<IQueryHandler<GetDinner, DinnerView?>, GetDinnerHandler>();
        services.AddTransient<ICommandHandler<CookDinner>, CookDinnerHandler>();
        services.AddRoute66(route66Options =>
        {
            route66Options.Source = new Uri(Source);
            if (rememberHandledMessages)
            {
                route66Options.RememberHandledMessages(TimeSpan.FromHours(1));
            }
        });
        var serviceProvider = services.BuildServiceProvider();

        return new ReceivedMessageProcessor(
            new Dictionary<string, Type> { [GetDinnerType] = typeof(GetDinner), [CookDinnerType] = typeof(CookDinner) },
            new SystemTextJsonMessageSerializer(),
            serviceProvider.GetRequiredService<HandlerRunner>(),
            serviceProvider.GetService<IHandledMessageStore>(),
            _logger,
            serviceProvider.GetRequiredService<Route66Metrics>(),
            serviceProvider.GetRequiredService<MessageEnvelopeFactory>());
    }

    // Sent from inside another handler of the asking application, in a conversation an HTTP request began.
    private void Deliver(string type, string data)
    {
        _query = new MessageEnvelope(
            "query-message-1", "https://late4dtrain.com/front-of-house", type, DateTimeOffset.UtcNow, "application/json",
            "conversation-from-request", "askers-handled-message", Encoding.UTF8.GetBytes(data));

        _results.Add(_application!.ProcessAsync(_query).GetAwaiter().GetResult());
    }

    [MessageType(GetDinnerType)]
    public sealed record GetDinner(Guid DinnerId, bool KitchenClosed, bool DeadLetter = false) : IQuery<DinnerView?>;

    [MessageType(CookDinnerType)]
    public sealed record CookDinner(Guid DinnerId) : ICommand;

    public sealed record DinnerView(Guid DinnerId, string Dish);

    public sealed record AskedQuery(string MessageId, string CorrelationId, string? CausationId);

    public sealed class Asked
    {
        public List<AskedQuery> Queries { get; } = new();
    }

    public sealed class GetDinnerHandler : IQueryHandler<GetDinner, DinnerView?>
    {
        private readonly Asked _asked;

        public GetDinnerHandler(Asked asked)
        {
            _asked = asked;
        }

        public Task<DinnerView?> HandleAsync(IQueryContext<GetDinner> context, CancellationToken cancellationToken = default)
        {
            _asked.Queries.Add(new AskedQuery(context.MessageId, context.CorrelationId, context.CausationId));
            if (context.Query.DeadLetter)
            {
                throw new DeadLetterMessageException("This dinner query cannot be fulfilled.");
            }

            if (context.Query.KitchenClosed)
            {
                throw new InvalidOperationException("The kitchen is closed.");
            }

            return Task.FromResult(context.Query.DinnerId == Guid.Empty ? null : new DinnerView(context.Query.DinnerId, "Risotto"));
        }
    }

    public sealed class CookDinnerHandler : ICommandHandler<CookDinner>
    {
        public Task HandleAsync(IMessageContext<CookDinner> context, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}
