using System.Text.Json;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaDirectOutboxTests
{
    [Fact]
    public async Task ADirectCommandCanContinueItsOwnSagaAndAppendMessagesAfterTheOriginalBatch()
    {
        var recorder = new Recorder();
        await using var services = Build(recorder);
        var router = services.GetRequiredService<IRoute66Router>();

        await router.SendAsync(new Start());

        recorder.Continuations.Should().Be(1);
        recorder.Notices.Should().Equal("started", "continued");
        var stored = await services.GetRequiredService<ISagaStateStore>().FindAsync("test", "one");
        stored!.UnsentMessages.Should().BeNull();
        JsonSerializer.Deserialize<State>(stored.State!)!.Steps.Should().Be(2);
    }

    [Fact]
    public async Task ASecondSagaKeyCanCallBackIntoTheFirstAcrossAnAsyncBoundary()
    {
        var recorder = new Recorder();
        await using var services = Build(recorder);
        var router = services.GetRequiredService<IRoute66Router>();
        var store = services.GetRequiredService<ISagaStateStore>();

        await router.SendAsync(new Start(ViaOtherKey: true));

        recorder.Continuations.Should().Be(1);
        recorder.Notices.Should().Equal("other", "started", "continued");
        (await store.FindAsync("test", "one"))!.UnsentMessages.Should().BeNull();
        (await store.FindAsync("test", "two"))!.UnsentMessages.Should().BeNull();
    }

    [Fact]
    public async Task AFailureAfterReentryKeepsTheEntireBatchAndDoesNotRepeatTheSavedStepOnRetry()
    {
        var recorder = new Recorder { FailOnceOn = "started" };
        await using var services = Build(recorder);
        var router = services.GetRequiredService<IRoute66Router>();
        var store = services.GetRequiredService<ISagaStateStore>();

        await router.SendAsync(new Start());

        var pending = await store.FindAsync("test", "one");
        pending!.UnsentMessages.Should().Contain(nameof(Continue)).And.Contain("started").And.Contain("continued");
        await ResendAsync(store, router, services.GetRequiredService<SagaSettings>());
        recorder.Continuations.Should().Be(1);
        recorder.Notices.Should().Equal("started", "continued");
        recorder.Attempts[0].Should().Be(recorder.Attempts[1]);
        (await store.FindAsync("test", "one"))!.UnsentMessages.Should().BeNull();
    }

    [Fact]
    public async Task ExplicitCancelDuringReentryKeepsOnlyTheUnsentFinalEventUntilItsRetry()
    {
        var recorder = new Recorder { FailOnceOn = "cancelled" };
        await using var services = Build(recorder);
        var router = services.GetRequiredService<IRoute66Router>();
        var store = services.GetRequiredService<ISagaStateStore>();

        await router.SendAsync(new Start(Cancel: true));

        var pending = await store.FindAsync("test", "one");
        pending!.State.Should().BeNull();
        pending.UnsentMessages.Should().Contain("cancelled").And.NotContain(nameof(Continue)).And.NotContain("started");
        await ResendAsync(store, router, services.GetRequiredService<SagaSettings>());
        recorder.Continuations.Should().Be(1);
        recorder.Notices.Should().Equal("started", "cancelled");
        recorder.Attempts[1].Should().Be(recorder.Attempts[2]);
        (await store.FindAsync("test", "one")).Should().BeNull();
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
