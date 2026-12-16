using System.Diagnostics.Metrics;
using System.Text;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class PendingQueriesFixture
{
    private const string GetDinnerType = "com.late4dtrain.dinner.get.v1";
    private static readonly Guid DinnerId = Guid.Parse("8a1d2c3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d");
    private static readonly TimeSpan LongEnough = TimeSpan.FromSeconds(10);

    private readonly SystemTextJsonMessageSerializer _serializer = new();
    private readonly MessageEnvelopeFactory _kitchen = new(new Uri("https://late4dtrain.com/kitchen"));
    private readonly FakeLogger<PendingQueries> _logger = new();
    private readonly MetricCollector<double> _queryDurations;
    private readonly PendingQueries _pending;
    private readonly MessageEnvelope _query = new(
        "query-message-1", "https://late4dtrain.com/front-of-house", GetDinnerType, DateTimeOffset.UtcNow, "application/json",
        "conversation-from-request", null, Encoding.UTF8.GetBytes($$"""{"DinnerId":"{{DinnerId}}"}"""));

    private PendingQueries.ExpectedAnswer? _expected;
    private PendingQueries.ExpectedAnswer? _replacement;
    private Task<DinnerView?>? _reading;
    private bool _answered;

    public PendingQueriesFixture()
    {
        var serviceProvider = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var meterFactory = serviceProvider.GetRequiredService<IMeterFactory>();
        _queryDurations = new MetricCollector<double>(meterFactory, Route66Telemetry.MeterName, "route66.query.duration");
        _pending = new PendingQueries(_logger, new Route66Metrics(meterFactory));
    }

    public void GivenAQueryWaitingForItsAnswer()
    {
        _expected = _pending.Expect(_query, typeof(GetDinner), "rabbitmq", "kitchen-queries");
    }

    public void GivenItsAnswerHasAlreadyArrived()
    {
        _pending.TryAnswer(Answer(new DinnerView(DinnerId, "Risotto")));
    }

    public void GivenAnotherQueryReusesTheId()
    {
        _replacement = _pending.Expect(_query, typeof(GetDinner), "rabbitmq", "kitchen-queries");
    }

    public void GivenAQueryThatHasStoppedWaiting()
    {
        GivenAQueryWaitingForItsAnswer();
        _expected!.Dispose();
    }

    public void WhenItsAnswerArrives()
    {
        WhenReadingTheAnswer();
        _pending.TryAnswer(Answer(new DinnerView(DinnerId, "Risotto")));
    }

    public void WhenItsAnswerArrivesLate()
    {
        _answered = _pending.TryAnswer(Answer(new DinnerView(DinnerId, "Risotto")));
    }

    public void WhenReadingTheAnswer()
    {
        _reading = _expected!.ReadAsync<DinnerView?>(LongEnough, _serializer);
    }

    public void WhenDisposingTheFirstWaiter()
    {
        _expected!.Dispose();
    }

    public void WhenTheCallerCancelsAfterDisposalAndIdReuse()
    {
        using var cancellation = new CancellationTokenSource();
        _reading = _expected!.ReadAsync<DinnerView?>(LongEnough, _serializer, cancellation.Token);
        _expected.Dispose();
        GivenAnotherQueryReusesTheId();
        cancellation.Cancel();
    }

    public void WhenAnAnswerWithNoDataArrives()
    {
        WhenReadingTheAnswer();
        _pending.TryAnswer(Answer<DinnerView?>(null));
    }

    public void WhenAFailedAnswerArrives()
    {
        WhenReadingTheAnswer();
        _pending.TryAnswer(_kitchen.CreateFailedAnswerAsync(_query, "System.InvalidOperationException", "The kitchen is closed.", _serializer).GetAwaiter().GetResult());
    }

    public void WhenAnAnswerOfAnotherTypeArrives()
    {
        WhenReadingTheAnswer();
        _pending.TryAnswer(new MessageEnvelope(
            "answer-message-1", "https://late4dtrain.com/kitchen", "com.late4dtrain.dinner.cooked.v1", DateTimeOffset.UtcNow,
            "application/json", "conversation-from-request", _query.Id, Encoding.UTF8.GetBytes("{}")));
    }

    public void WhenNoAnswerArrivesInTime()
    {
        _reading = _expected!.ReadAsync<DinnerView?>(TimeSpan.FromMilliseconds(50), _serializer);
    }

    public void WhenTheCallerCancelsWhileWaiting()
    {
        var cancellation = new CancellationTokenSource();
        _reading = _expected!.ReadAsync<DinnerView?>(LongEnough, _serializer, cancellation.Token);
        cancellation.Cancel();
    }

    public void ThenTheResultShouldBeTheDinner()
    {
        _reading!.GetAwaiter().GetResult().Should().Be(new DinnerView(DinnerId, "Risotto"));
    }

    public void ThenTheSecondQueryShouldReceiveItsOwnAnswer()
    {
        using var replacement = _replacement!;
        _pending.Count.Should().Be(1);
        var secondDinner = new DinnerView(DinnerId, "Ravioli");
        _pending.TryAnswer(Answer(secondDinner)).Should().BeTrue();
        replacement.ReadAsync<DinnerView?>(LongEnough, _serializer).GetAwaiter().GetResult().Should().Be(secondDinner);
        _pending.Count.Should().Be(0);
    }

    public void ThenTheResultShouldBeNull()
    {
        _reading!.GetAwaiter().GetResult().Should().BeNull();
    }

    public void ThenNoQueryShouldBeWaiting()
    {
        _reading!.ContinueWith(_ => { }).GetAwaiter().GetResult();

        _pending.Count.Should().Be(0);
    }

    public void ThenTheQueryDurationShouldBeRecordedWithoutAnError()
    {
        var measurement = _queryDurations.GetMeasurementSnapshot().Should().ContainSingle().Subject;

        measurement.Tags.Should().Contain("route66.message.type", typeof(GetDinner).FullName)
            .And.Contain("messaging.system", "rabbitmq")
            .And.Contain("messaging.destination.name", "kitchen-queries")
            .And.NotContainKey("error.type");
    }

    public void ThenTheQueryDurationShouldBeRecordedWithTheError(string errorType)
    {
        _queryDurations.GetMeasurementSnapshot().Should().ContainSingle()
            .Which.Tags.Should().Contain("error.type", errorType);
    }

    public void ThenReadingShouldThrowQueryFailedExceptionWithTheFailure()
    {
        var exception = Read().Should().Throw<QueryFailedException>().Which;

        exception.QueryType.Should().Be(typeof(GetDinner));
        exception.MessageId.Should().Be("query-message-1");
        exception.AnsweredBy.Should().Be("https://late4dtrain.com/kitchen");
        exception.ErrorType.Should().Be("System.InvalidOperationException");
        exception.ErrorMessage.Should().Be("The kitchen is closed.");
        exception.Message.Should().Be(
            $"{typeof(GetDinner).FullName} query-message-1 failed in https://late4dtrain.com/kitchen: System.InvalidOperationException: The kitchen is closed.");
    }

    public void ThenReadingShouldThrowQueryFailedExceptionBecauseOfTheType()
    {
        var exception = Read().Should().Throw<QueryFailedException>().Which;

        exception.ErrorType.Should().Be(QueryAnswers.RejectedErrorType);
        exception.ErrorMessage.Should().Be(
            $"The answer is a com.late4dtrain.dinner.cooked.v1, not {GetDinnerType}.answered or {GetDinnerType}.failed.");
    }

    public void ThenReadingShouldThrowQueryTimeoutException()
    {
        var exception = Read().Should().Throw<QueryTimeoutException>().Which;

        exception.Should().BeAssignableTo<TimeoutException>();
        exception.QueryType.Should().Be(typeof(GetDinner));
        exception.DestinationName.Should().Be("kitchen-queries");
        exception.Timeout.Should().Be(TimeSpan.FromMilliseconds(50));
        exception.Message.Should().Be($"No answer to {typeof(GetDinner).FullName} query-message-1 from kitchen-queries within 00:00:00.0500000.");
    }

    public void ThenReadingShouldThrowOperationCanceledException()
    {
        Read().Should().Throw<OperationCanceledException>();
    }

    public void ThenTheAnswerShouldBeIgnoredAndLogged()
    {
        _answered.Should().BeFalse();

        var record = _logger.Collector.GetSnapshot().Should().ContainSingle(log => log.Id.Id == 1008).Subject;
        record.Level.Should().Be(LogLevel.Debug);
        record.GetStructuredStateValue("QueryMessageId").Should().Be("query-message-1");
    }

    private Action Read()
    {
        return () => _reading!.GetAwaiter().GetResult();
    }

    private MessageEnvelope Answer<TResult>(TResult result)
    {
        return _kitchen.CreateAnswerAsync(_query, result, _serializer).GetAwaiter().GetResult();
    }

    [MessageType(GetDinnerType)]
    public sealed record GetDinner(Guid DinnerId) : IQuery<DinnerView?>;

    public sealed record DinnerView(Guid DinnerId, string Dish);
}
