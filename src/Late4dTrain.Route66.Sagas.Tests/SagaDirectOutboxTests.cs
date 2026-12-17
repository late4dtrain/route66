using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaDirectOutboxTests
{
    [Theory]
    [AutoData]
    public async Task ADirectCommandCanContinueItsOwnSagaAndAppendMessagesAfterTheOriginalBatch(DirectFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenASagaThatSendsToItself())
                .When(_ => fixture.WhenTheSagaStarts())
                .Then(_ => fixture.ThenTheContinuationAppendsToTheOriginalBatch())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task ASecondSagaKeyCanCallBackIntoTheFirstAcrossAnAsyncBoundary(DirectFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenASagaThatSendsToItself())
                .When(_ => fixture.WhenAnotherKeyCallsBackIntoTheSaga())
                .Then(_ => fixture.ThenBothBatchesDrainInOrder())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task AFailureAfterReentryKeepsOnlyTheUnsentSuffixAndDoesNotRepeatTheSavedStepOnRetry(DirectFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAFailureOn("started"))
                .When(_ => fixture.WhenTheSagaStarts())
                .Then(_ => fixture.ThenTheRemainingNoticesCanBeRetriedWithoutRepeatingTheStep())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task ExplicitCancelDuringReentryKeepsOnlyTheUnsentFinalEventUntilItsRetry(DirectFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAFailureOn("cancelled"))
                .When(_ => fixture.WhenTheContinuationCancels())
                .Then(_ => fixture.ThenOnlyTheFinalEventIsRetried())
                .BDDfy();
        }
    }

    public sealed class DirectFixture : IAsyncDisposable
    {
        private readonly Recorder _recorder = new();
        private ServiceProvider _services = null!;
        private IRoute66Router Router => _services.GetRequiredService<IRoute66Router>();
        private ISagaStateStore Store => _services.GetRequiredService<ISagaStateStore>();

        public void GivenASagaThatSendsToItself() => _services = Build(_recorder);

        public void GivenAFailureOn(string status)
        {
            _recorder.FailOnceOn = status;
            GivenASagaThatSendsToItself();
        }

        public Task WhenTheSagaStarts() => Router.SendAsync(new Start());

        public Task WhenAnotherKeyCallsBackIntoTheSaga() => Router.SendAsync(new Start(ViaOtherKey: true));

        public Task WhenTheContinuationCancels() => Router.SendAsync(new Start(Cancel: true));

        public async Task ThenTheContinuationAppendsToTheOriginalBatch()
        {
            _recorder.Continuations.ShouldBe(1);
            _recorder.Notices.ShouldBe(new[] { "started", "continued" });
            var stored = await Store.FindAsync("test", "one");
            stored!.UnsentMessages.ShouldBeNull();
            JsonSerializer.Deserialize<State>(stored.State!)!.Steps.ShouldBe(2);
        }

        public async Task ThenBothBatchesDrainInOrder()
        {
            _recorder.Continuations.ShouldBe(1);
            _recorder.Notices.ShouldBe(new[] { "other", "started", "continued" });
            (await Store.FindAsync("test", "one"))!.UnsentMessages.ShouldBeNull();
            (await Store.FindAsync("test", "two"))!.UnsentMessages.ShouldBeNull();
        }

        public async Task ThenTheRemainingNoticesCanBeRetriedWithoutRepeatingTheStep()
        {
            var pending = await Store.FindAsync("test", "one");
            var messages = pending!.UnsentMessages.ShouldNotBeNull();
            messages.ShouldNotContain(nameof(Continue), Case.Sensitive);
            messages.ShouldContain("started", Case.Sensitive);
            messages.ShouldContain("continued", Case.Sensitive);
            await ResendAsync(Store, Router, _services.GetRequiredService<SagaSettings>());
            _recorder.Continuations.ShouldBe(1);
            _recorder.Notices.ShouldBe(new[] { "started", "continued" });
            _recorder.Attempts[0].ShouldBe(_recorder.Attempts[1]);
            (await Store.FindAsync("test", "one"))!.UnsentMessages.ShouldBeNull();
        }

        public async Task ThenOnlyTheFinalEventIsRetried()
        {
            var pending = await Store.FindAsync("test", "one");
            pending!.State.ShouldBeNull();
            var messages = pending.UnsentMessages.ShouldNotBeNull();
            messages.ShouldContain("cancelled", Case.Sensitive);
            messages.ShouldNotContain(nameof(Continue), Case.Sensitive);
            messages.ShouldNotContain("started", Case.Sensitive);
            await ResendAsync(Store, Router, _services.GetRequiredService<SagaSettings>());
            _recorder.Continuations.ShouldBe(1);
            _recorder.Notices.ShouldBe(new[] { "started", "cancelled" });
            _recorder.Attempts[1].ShouldBe(_recorder.Attempts[2]);
            (await Store.FindAsync("test", "one")).ShouldBeNull();
        }

        public ValueTask DisposeAsync() => _services?.DisposeAsync() ?? default;
    }

    private static Task ResendAsync(ISagaStateStore store, IRoute66Router router, SagaSettings settings)
    {
        // Make even a write in the current clock tick eligible for a sweep.
        return new SagaUnsentMessageResender(store, router, TimeProvider.System, NullLogger.Instance, TimeSpan.FromMinutes(-1), settings).ResendAsync();
    }

    private static ServiceProvider Build(Recorder recorder)
    {
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        services.AddSingleton<IEventHandler<Notice>>(recorder);
        services.AddRoute66(routes =>
        {
            routes.UseDirect(direct =>
            {
                direct.Send<Start>();
                direct.Send<Continue>();
                direct.Publish<Notice>();
            });
            routes.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<TestSaga, State>().Named("test")
                    .StartsWith<Start>(message => message.Key)
                    .ContinuesWith<Continue>(_ => recorder.ContinuationKey());
            });
        });
        return services.BuildServiceProvider();
    }

    public sealed record Start(bool Cancel = false, bool ViaOtherKey = false, string Key = "one") : ICommand;
    public sealed record Continue(bool Cancel) : ICommand;
    public sealed record Notice(string Status) : IEvent;

    public sealed class State
    {
        public int Steps { get; set; }
    }

    public sealed class TestSaga(Recorder recorder) :
        IStartSagaHandler<State, Start>, IContinueSagaHandler<State, Continue>
    {
        public async Task HandleAsync(ISagaContext<State, Start> context, CancellationToken cancellationToken)
        {
            context.State.Steps++;
            if (context.Message.ViaOtherKey)
            {
                await context.SendAsync(new Start(Key: "two"), cancellationToken);
            }
            else
            {
                await Task.Yield();
                await context.SendAsync(new Continue(context.Message.Cancel), cancellationToken);
            }

            await context.PublishAsync(new Notice(context.SagaKey == "one" ? "started" : "other"), cancellationToken);
        }

        public Task HandleAsync(ISagaContext<State, Continue> context, CancellationToken cancellationToken)
        {
            recorder.Continuations++;
            context.State.Steps++;
            if (context.Message.Cancel)
            {
                context.Cancel();
            }

            return context.PublishAsync(new Notice(context.IsCancelled ? "cancelled" : "continued"), cancellationToken);
        }
    }

    public sealed class Recorder : IEventHandler<Notice>
    {
        private int _deliveries;
        public int Continuations { get; set; }
        public List<string> Notices { get; } = new();
        public List<string> Attempts { get; } = new();
        public string? FailOnceOn { get; set; }

        // Bound the original recursive failure so a regression cannot crash the test host.
        public string ContinuationKey() => ++_deliveries <= 5 ? "one" : throw new InvalidOperationException("Repeated outbox delivery.");

        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken cancellationToken)
        {
            Attempts.Add(context.MessageId);
            if (FailOnceOn == context.Message.Status)
            {
                FailOnceOn = null;
                throw new InvalidOperationException("Failed to deliver notice.");
            }

            Notices.Add(context.Message.Status);
            return Task.CompletedTask;
        }
    }
}
