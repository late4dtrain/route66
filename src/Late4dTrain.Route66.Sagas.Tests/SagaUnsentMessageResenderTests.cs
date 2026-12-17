using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaUnsentMessageResenderTests
{
    [Theory]
    [AutoData]
    public async Task TwoFullPagesOfFailuresCannotBlockALaterSagaAndAreRetriedWithTheirOriginalIds(ResenderFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenTwoPagesOfFailuresAndOneLaterSaga())
                .When(_ => fixture.WhenSweepingThreePages())
                .Then(_ => fixture.ThenTheLaterSagaIsSentAndTheFailuresAreUnchanged())
                .And(_ => fixture.AndRetriesPreserveTheOriginalIds())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task AFullPageDoesNotDelayTheNextPassWhenThereAreNoMoreOldMessages(ResenderFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenOneFullPageOfFailures())
                .When(_ => fixture.WhenSweepingOnePage())
                .Then(_ => fixture.ThenTheNextSweepImmediatelyRetriesTheFailures())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task AFailedSendCannotOverwriteAConcurrentChangeToStateOrTheOutbox(ResenderFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAConcurrentChangeDuringFailure())
                .When(_ => fixture.WhenSweepingOnePage())
                .Then(_ => fixture.ThenTheReplacementIsPreservedAndBothMessagesAreSentOnRetry())
                .BDDfy();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APageThatCannotBeReadOrRefreshedReleasesTheCutoffAfterAnOutage(bool failReads)
    {
        await using var fixture = new ResenderFixture { FailFirst = 200 };
        await fixture.SeedAsync(200);
        (await fixture.SweepAsync()).ShouldBe(100);

        fixture.Store.FailReads = failReads;
        fixture.Store.FailWrites = !failReads;
        (await fixture.SweepAsync()).ShouldBe(100);

        fixture.Store.FailReads = fixture.Store.FailWrites = false;
        fixture.FailFirst = 0;
        (await fixture.SweepAsync()).ShouldBe(100);
        (await fixture.Store.FindAsync("test", "000"))!.UnsentMessages.ShouldBeNull();
        (await fixture.SweepAsync()).ShouldBe(100);
        (await fixture.SweepAsync()).ShouldBe(0);
    }

    [Theory]
    [AutoData]
    public async Task CancellationDuringFailureHandlingLeavesTheOriginalRecordAndStopsTheSweep(ResenderFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenOneFullPageOfFailures())
                .When(_ => fixture.WhenTheSweepIsCancelledWhileDeferringTheFirstRecord())
                .Then(_ => fixture.ThenTheOriginalRecordRemainsAndNoOtherMessageIsAttempted())
                .BDDfy();
        }
    }

    public sealed record Notice(int Index) : IEvent;

    private static UnsentMessage Message(int index) =>
        UnsentMessages.Event(new Notice(index), new MessageMetadata($"message-{index}", "conversation", "start"),
            new MessageMetadata("start", "conversation", null).Identity.StorageKey);

    public sealed class ResenderFixture : IEventHandler<Notice>, IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly SagaUnsentMessageResender _resender;
        internal KeyOrderedStore Store { get; } = new();
        internal int FailFirst { get; set; }
        private Func<Task>? BeforeFailure { get; set; }
        private List<string> Attempts { get; } = new();

        private StoredSagaState? _original;
        private SagaRecord _replacement = null!;
        private readonly List<int> _sweeps = new();
        private Exception? _error;

        public ResenderFixture()
        {
            var services = new ServiceCollection();
            services.AddSingleton<IEventHandler<Notice>>(this);
            services.AddRoute66(routes => routes.UseDirect(direct => direct.Publish<Notice>()));
            _provider = services.BuildServiceProvider();
            _resender = new SagaUnsentMessageResender(Store, _provider.GetRequiredService<IRoute66Router>(), Store,
                NullLogger.Instance, TimeSpan.FromSeconds(30), new SagaSettings(100, "tests", ["test"]));
        }

        public async Task GivenTwoPagesOfFailuresAndOneLaterSaga()
        {
            FailFirst = 200;
            await SeedAsync(201);
            _original = await Store.FindAsync("test", "000");
        }

        public async Task GivenOneFullPageOfFailures()
        {
            FailFirst = 100;
            await SeedAsync(100);
        }

        public async Task GivenAConcurrentChangeDuringFailure()
        {
            FailFirst = 1;
            await SeedAsync(100);
            var original = await Store.FindAsync("test", "000");
            _replacement = new SagaRecord(null, UnsentMessages.Append(original!.UnsentMessages, [Message(101)]), original.HandledMessageIds);
            BeforeFailure = () => Store.UpdateAsync("test", "000", _replacement, original.Version);
        }

        public async Task WhenSweepingOnePage() => _sweeps.Add(await SweepAsync());

        public async Task WhenSweepingThreePages()
        {
            for (var i = 0; i < 3; i++)
            {
                await WhenSweepingOnePage();
            }
        }

        public async Task WhenTheSweepIsCancelledWhileDeferringTheFirstRecord()
        {
            using var cancellation = new CancellationTokenSource();
            _original = await Store.FindAsync("test", "000");
            Store.BeforeUpdate = cancellation.Cancel;
            _error = await Record.ExceptionAsync(() => SweepAsync(cancellation.Token));
        }

        public async Task ThenTheLaterSagaIsSentAndTheFailuresAreUnchanged()
        {
            _sweeps.ShouldBe(new[] { 100, 100, 1 });
            Attempts.ShouldBe(Enumerable.Range(0, 201).Select(i => $"message-{i}"));
            (await Store.FindAsync("test", "200"))!.UnsentMessages.ShouldBeNull();
            var deferred = await Store.FindAsync("test", "000");
            deferred!.State.ShouldBe(_original!.State);
            deferred.HandledMessageIds.ShouldBe(_original.HandledMessageIds);
            deferred.UnsentMessages.ShouldBe(_original.UnsentMessages);
        }

        public async Task AndRetriesPreserveTheOriginalIds()
        {
            FailFirst = 0;
            (await SweepAsync()).ShouldBe(100);
            (await SweepAsync()).ShouldBe(100);
            Attempts.Skip(201).ShouldBe(Enumerable.Range(0, 200).Select(i => $"message-{i}"));
            (await Store.FindAsync("test", "000"))!.UnsentMessages.ShouldBeNull();
        }

        public async Task ThenTheNextSweepImmediatelyRetriesTheFailures()
        {
            _sweeps.ShouldHaveSingleItem().ShouldBe(100);
            FailFirst = 0;
            (await SweepAsync()).ShouldBe(100);
            (await SweepAsync()).ShouldBe(0);
        }

        public async Task ThenTheReplacementIsPreservedAndBothMessagesAreSentOnRetry()
        {
            _sweeps.ShouldHaveSingleItem().ShouldBe(100);
            var latest = await Store.FindAsync("test", "000");
            latest!.State.ShouldBeNull();
            latest.UnsentMessages.ShouldBe(_replacement.UnsentMessages);
            latest.HandledMessageIds.ShouldBe(_replacement.HandledMessageIds);
            FailFirst = 0;
            (await SweepAsync()).ShouldBe(1);
            Attempts.TakeLast(2).ShouldBe(new[] { "message-0", "message-101" });
            (await Store.FindAsync("test", "000")).ShouldBeNull();
        }

        public async Task ThenTheOriginalRecordRemainsAndNoOtherMessageIsAttempted()
        {
            _error.ShouldBeAssignableTo<OperationCanceledException>();
            Attempts.ShouldBe(new[] { "message-0" });
            (await Store.FindAsync("test", "000")).ShouldBeEquivalentTo(_original);
        }

        public async Task SeedAsync(int count)
        {
            for (var i = 0; i < count; i++)
            {
                var history = new SagaHistory { InstanceId = $"instance-{i}" };
                var record = new SagaRecord("""{"Step":1}""", UnsentMessages.Append(null, [Message(i)]),
                    history.Remember("start", new SagaSettings(100, "tests", ["test"])));
                await Store.InsertAsync("test", $"{i:D3}", record);
            }
        }

        public Task<int> SweepAsync(CancellationToken cancellationToken = default)
        {
            // Every previous attempt would be eligible again if the cutoff moved on each sweep.
            Store.Now += TimeSpan.FromMinutes(1);
            return _resender.ResendAsync(cancellationToken);
        }

        public async Task HandleAsync(IMessageContext<Notice> context, CancellationToken cancellationToken)
        {
            Attempts.Add(context.MessageId);
            if (context.Message.Index < FailFirst)
            {
                if (BeforeFailure is not null)
                {
                    await BeforeFailure();
                }

                throw new InvalidOperationException("Delivery failed.");
            }
        }

        public ValueTask DisposeAsync() => _provider.DisposeAsync();
    }

    // Use the in-memory store's real version checks, with the key ordering of Azure Tables and a manual clock.
    internal sealed class KeyOrderedStore : TimeProvider, ISagaStateStore
    {
        private readonly InMemorySagaStateStore _inner = new();
        private readonly SortedDictionary<string, DateTimeOffset> _pending = new(StringComparer.Ordinal);
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public bool FailReads { get; set; }
        public bool FailWrites { get; set; }
        public Action? BeforeUpdate { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;

        public Task<StoredSagaState?> FindAsync(string sagaName, string sagaKey, CancellationToken cancellationToken = default) =>
            FailReads ? throw new IOException("Read failed.") : _inner.FindAsync(sagaName, sagaKey, cancellationToken);

        public async Task<string> InsertAsync(string sagaName, string sagaKey, SagaRecord record, CancellationToken cancellationToken = default)
        {
            var version = await _inner.InsertAsync(sagaName, sagaKey, record, cancellationToken);
            _pending.Add(sagaKey, Now);
            return version;
        }

        public async Task<string> UpdateAsync(string sagaName, string sagaKey, SagaRecord record, string version, CancellationToken cancellationToken = default)
        {
            BeforeUpdate?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (FailWrites)
            {
                throw new IOException("Write failed.");
            }

            var updated = await _inner.UpdateAsync(sagaName, sagaKey, record, version, cancellationToken);
            if (record.UnsentMessages is null)
            {
                _pending.Remove(sagaKey);
            }
            else
            {
                _pending[sagaKey] = Now;
            }

            return updated;
        }

        public async Task DeleteAsync(string sagaName, string sagaKey, string version, CancellationToken cancellationToken = default)
        {
            await _inner.DeleteAsync(sagaName, sagaKey, version, cancellationToken);
            _pending.Remove(sagaKey);
        }

        public Task<IReadOnlyList<SagaIdentity>> FindWithUnsentMessagesAsync(DateTimeOffset changedBefore, int maxCount, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<SagaIdentity>>(_pending.Where(item => item.Value < changedBefore)
                .Take(maxCount).Select(item => new SagaIdentity("test", item.Key)).ToList());
        }
    }
}
