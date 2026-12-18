using System.Diagnostics.Metrics;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class BrokerQueryLifetimeTests
{
    [Theory]
    [AutoData]
    public async Task CancellationReachesSynchronousPublicationWithoutATotalBudget(Guid id)
    {
        var pending = new PendingQueries();
        using var caller = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var query = Task.Run(() => pending.ExecuteAsync<int>(typeof(Ask), "test", id.ToString(), TimeSpan.FromSeconds(30),
            new SystemTextJsonMessageSerializer(), request =>
            {
                started.SetResult();
                WaitHandle.WaitAny(new[] { request.Token.WaitHandle, release.WaitHandle });
                request.Token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            }, caller.Token));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            caller.Cancel();
            var error = await Assert.ThrowsAsync<OperationCanceledException>(() => query.WaitAsync(TimeSpan.FromSeconds(2)));
            error.CancellationToken.ShouldBe(caller.Token);
        }
        finally
        {
            release.Set();
        }
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void AStalledSerializerCannotOutliveTheCallersDeadline(bool writing, Guid id)
    {
        var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenABlockedSerializer(writing))
            .When(_ => fixture.WhenTheDeadlineElapses())
            .Then(_ => fixture.ThenTheCallerTimesOut())
            .And(_ => fixture.AndNoRegistrationSurvives())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task AShorterTotalBudgetCapsTheReplyTimerBeforeItIsCreated(Guid id)
    {
        var limits = new BrokerQueryOptions { TotalTimeout = TimeSpan.FromSeconds(10) };
        var pending = new PendingQueries(null, null, limits, null);
        var factory = new MessageEnvelopeFactory(new Uri("urn:orders"));
        var serializer = new SystemTextJsonMessageSerializer();
        var value = await pending.ExecuteAsync<int>(typeof(Ask), "test", id.ToString(), TimeSpan.MaxValue,
            serializer, async request =>
            {
                var query = await request.PrepareAsync(factory, new Ask());
                pending.TryAnswer(await factory.CreateAnswerAsync(query, 42, serializer));
            }, default);
        value.ShouldBe(42);
        pending.Count.ShouldBe(0);
    }

    [Theory]
    [AutoData]
    public async Task TheDurationRecordsTheCallersTimeoutOnceEvenWhenPublicationCompletesLate(Guid id)
    {
        var metrics = new Route66Metrics();
        using var meter = metrics.Meter;
        using var durations = new MetricCollector<double>(metrics.QueryDuration);
        var clock = new FakeTimeProvider();
        var limits = new BrokerQueryOptions { TotalTimeout = TimeSpan.FromMilliseconds(30) };
        var pending = new PendingQueries(null, metrics, limits, clock);
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asking = pending.ExecuteAsync<int>(typeof(Ask), "test", id.ToString(), TimeSpan.FromSeconds(30),
            new SystemTextJsonMessageSerializer(), async request =>
            {
                await request.PrepareAsync(new MessageEnvelopeFactory(new Uri("urn:orders")), new Ask());
                published.SetResult();
                await release.Task;
            }, default);
        try
        {
            await published.Task.WaitAsync(TimeSpan.FromSeconds(2));
            clock.Advance(limits.TotalTimeout.Value);
            await Assert.ThrowsAsync<QueryTimeoutException>(() => asking.WaitAsync(TimeSpan.FromSeconds(2)));
            durations.GetMeasurementSnapshot().ShouldHaveSingleItem().Tags
                .ShouldContainKeyAndValue("error.type", typeof(QueryTimeoutException).FullName!);
        }
        finally
        {
            release.TrySetResult();
        }
        await pending.ShutdownAsync(_ => Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(2));
        durations.GetMeasurementSnapshot().Count.ShouldBe(1);
    }

    [Theory]
    [AutoData]
    public async Task AThrowingDurationListenerCannotReplaceAnAnswerOrAnError(Guid id)
    {
        var metrics = new Route66Metrics();
        using var meter = metrics.Meter;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter == meter && instrument.Name == "route66.query.duration")
                owner.EnableMeasurementEvents(instrument);
        };
        var calls = 0;
        listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
        {
            calls++;
            throw new InvalidOperationException();
        });
        listener.Start();
        var factory = new MessageEnvelopeFactory(new Uri("urn:orders"));
        var serializer = new SystemTextJsonMessageSerializer();
        var pending = new PendingQueries(null, metrics);
        var query = await factory.CreateAsync(new Ask(), serializer);
        using var expected = pending.Expect(query, typeof(Ask), "test", id.ToString());
        pending.TryAnswer(await factory.CreateAnswerAsync(query, 42, serializer));
        (await expected.ReadAsync<int>(TimeSpan.FromSeconds(3), serializer)).ShouldBe(42);
        using var failed = pending.Expect(query, typeof(Ask), "test", id.ToString());
        pending.TryAnswer(await factory.CreateFailedAnswerAsync(query, "rejected", "missing", serializer));
        await Assert.ThrowsAsync<QueryFailedException>(() => failed.ReadAsync<int>(TimeSpan.FromSeconds(3), serializer));
        calls.ShouldBe(2);
        pending.Count.ShouldBe(0);
    }

    private sealed record Ask : IQuery<int>;

    private sealed class Scenario(Guid id) : IMessageSerializer
    {
        private readonly MessageEnvelopeFactory _factory = new(new Uri("urn:orders"));
        private readonly SystemTextJsonMessageSerializer _serializer = new();
        private readonly FakeTimeProvider _clock = new();
        private readonly TimeSpan _budget = TimeSpan.FromSeconds(2);
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private PendingQueries _pending = null!;
        private Task<int> _answer = null!;
        private bool _writing;
        private int _published;

        public string ContentType => "application/json";

        public async Task<string> SerializeAsync<T>(T message, CancellationToken cancellationToken)
        {
            if (_writing) await BlockAsync();
            return await _serializer.SerializeAsync(message, CancellationToken.None);
        }

        public async Task<object> DeserializeAsync(ReadOnlyMemory<byte> data, Type messageType, CancellationToken cancellationToken)
        {
            if (!_writing) await BlockAsync();
            return await _serializer.DeserializeAsync(data, messageType, CancellationToken.None);
        }

        private async Task BlockAsync()
        {
            _started.SetResult();
            await _resume.Task;
        }

        public void GivenABlockedSerializer(bool writing)
        {
            _writing = writing;
            _pending = new PendingQueries(null, null, new BrokerQueryOptions { TotalTimeout = _budget }, _clock);
            _answer = _pending.ExecuteAsync<int>(typeof(Ask), "test", id.ToString(), TimeSpan.FromSeconds(30),
                this, async request =>
                {
                    try
                    {
                        var query = await request.PrepareAsync(_factory, new Ask());
                        _published++;
                        _pending.TryAnswer(await _factory.CreateAnswerAsync(query, 42, _serializer));
                    }
                    finally
                    {
                        _finished.SetResult();
                    }
                }, default);
        }

        public async Task WhenTheDeadlineElapses()
        {
            await _started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            _clock.Advance(_budget);
        }

        public async Task ThenTheCallerTimesOut()
        {
            try
            {
                var error = await Assert.ThrowsAsync<QueryTimeoutException>(() => _answer.WaitAsync(TimeSpan.FromSeconds(2)));
                error.Timeout.ShouldBe(_budget);
                error.DestinationName.ShouldBe(id.ToString());
                _pending.Count.ShouldBe(0);
            }
            finally
            {
                _resume.SetResult();
            }
        }

        public async Task AndNoRegistrationSurvives()
        {
            await _finished.Task.WaitAsync(TimeSpan.FromSeconds(2));
            _pending.Count.ShouldBe(0);
            _published.ShouldBe(_writing ? 0 : 1);
        }
    }
}
