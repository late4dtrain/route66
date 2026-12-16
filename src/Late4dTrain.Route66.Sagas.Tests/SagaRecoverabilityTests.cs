using System.Text.Json;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaRecoverabilityTests
{
    [Fact]
    public async Task RetryingAFailedCancellationCannotCancelTheReplacementUnderTheSameKey()
    {
        var probe = new Probe();
        await using var provider = Build(probe);
        var router = provider.GetRequiredService<IEventRouter>();
        var store = provider.GetRequiredService<ISagaStateStore>();

        await router.PublishAsync(new Open(1));
        var cancellation = router.PublishAsync(new Abandon());
        await probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await router.PublishAsync(new Close());
        await router.PublishAsync(new Open(2));
        var replacement = await store.FindAsync("workflow", "key");
        JsonSerializer.Deserialize<State>(replacement!.State!)!.Generation.Should().Be(2);

        probe.Release.SetResult();
        await cancellation;

        probe.CancellationAttempts.Should().Equal(1);
        (await store.FindAsync("workflow", "key")).Should().BeEquivalentTo(replacement);
    }

    [Fact]
    public async Task RetryingTheSameInstanceReloadsStateAndDiscardsMessagesFromTheFailedAttempt()
    {
        var probe = new Probe();
        await using var provider = Build(probe);
        var router = provider.GetRequiredService<IEventRouter>();
        var store = provider.GetRequiredService<ISagaStateStore>();

        await router.PublishAsync(new Open(1));
        await router.PublishAsync(new Update());

        probe.ValuesAtEntry.Should().Equal(0, 0);
        probe.Delivered.Should().Equal("updated 2");
        var saved = await store.FindAsync("workflow", "key");
        JsonSerializer.Deserialize<State>(saved!.State!)!.Value.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedLaterSubscriberCannotRepeatATerminalStartAfterItsRecordIsDeleted(bool cancel)
    {
        var probe = new Probe();
        await using var provider = Build(probe);
        var router = provider.GetRequiredService<IEventRouter>();
        var store = provider.GetRequiredService<ISagaStateStore>();

        await router.PublishAsync(new CompleteImmediately(cancel));

        var startId = probe.Starts.Should().ContainSingle().Subject;
        probe.SubscriberAttempts.Should().Equal(startId, startId);
        probe.SubscriberSawDeletedRecord.Should().Equal(true, true);
        probe.Delivered.Should().Equal(cancel ? "cancelled" : "finished");
        (await store.FindAsync("workflow", "key")).Should().BeNull();

        // A separate publication can still start another workflow under the same key.
        await router.PublishAsync(new CompleteImmediately(cancel));
        probe.Starts.Should().HaveCount(2).And.OnlyHaveUniqueItems();
        probe.Delivered.Should().HaveCount(2);
    }

    private static ServiceProvider Build(Probe probe)
    {
        var services = new ServiceCollection();
        services.AddSingleton(probe);
        services.AddSingleton<IEventHandler<Notice>>(probe);
        services.AddRoute66(routes =>
        {
            routes.UseRecoverability(options =>
            {
                options.MaxRetries = 1;
                options.InitialDelay = TimeSpan.Zero;
                options.ShouldRetry = exception => exception is IOException;
            });
            routes.UseDirect(direct =>
            {
                direct.Publish<Open>();
                direct.Publish<Close>();
                direct.Publish<Abandon>();
                direct.Publish<Update>();
                direct.Publish<CompleteImmediately>();
                direct.Publish<Notice>();
            });
            routes.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<Workflow, State>().Named("workflow")
                    .StartsWith<Open>(_ => "key")
                    .EndsWith<Close>(_ => "key")
                    .CancelsWith<Abandon>(_ => "key")
                    .ContinuesWith<Update>(_ => "key")
                    .StartsWith<CompleteImmediately>(_ => "key");
            });
        });
        // This subscriber runs after the saga adapter, once its terminal record is gone.
        services.AddTransient<IEventHandler<CompleteImmediately>, LaterSubscriber>();
        return services.BuildServiceProvider(validateScopes: true);
    }

    public sealed record Open(int Generation) : IEvent;
    public sealed record Close : IEvent;
    public sealed record Abandon : IEvent;
    public sealed record Update : IEvent;
    public sealed record CompleteImmediately(bool Cancel) : IEvent;
    public sealed record Notice(string Status) : IEvent;

    public sealed class State
    {
        public int Generation { get; set; }
        public int Value { get; set; }
    }

    public sealed class Workflow(Probe probe) : IStartSagaHandler<State, Open>, IEndSagaHandler<State, Close>,
        ICancelSagaHandler<State, Abandon>, IContinueSagaHandler<State, Update>, IStartSagaHandler<State, CompleteImmediately>
    {
        public Task HandleAsync(ISagaContext<State, Open> context, CancellationToken token)
        {
            context.State.Generation = context.Message.Generation;
            return Task.CompletedTask;
        }

        public Task HandleAsync(ISagaContext<State, Close> context, CancellationToken token) => Task.CompletedTask;

        public async Task HandleAsync(ISagaContext<State, Abandon> context, CancellationToken token)
        {
            probe.CancellationAttempts.Add(context.State.Generation);
            if (probe.Entered.TrySetResult())
            {
                await probe.Release.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                throw new IOException("Failed before saving the cancellation.");
            }
        }

        public async Task HandleAsync(ISagaContext<State, Update> context, CancellationToken token)
        {
            probe.ValuesAtEntry.Add(context.State.Value);
            context.State.Value += probe.ValuesAtEntry.Count;
            await context.PublishAsync(new Notice($"updated {context.State.Value}"), token);
            if (probe.ValuesAtEntry.Count == 1)
            {
                throw new IOException("Failed after buffering a notice.");
            }
        }

        public Task HandleAsync(ISagaContext<State, CompleteImmediately> context, CancellationToken token)
        {
            probe.Starts.Add(context.MessageId);
            if (context.Message.Cancel)
            {
                context.Cancel();
            }
            else
            {
                context.Finish();
            }

            return context.PublishAsync(new Notice(context.IsCancelled ? "cancelled" : "finished"), token);
        }
    }

    public sealed class LaterSubscriber(Probe probe, ISagaStateStore store) : IEventHandler<CompleteImmediately>
    {
        public async Task HandleAsync(IMessageContext<CompleteImmediately> context, CancellationToken token)
        {
            probe.SubscriberAttempts.Add(context.MessageId);
            probe.SubscriberSawDeletedRecord.Add(await store.FindAsync("workflow", "key", token) is null);
            if (probe.SubscriberAttempts.Count == 1)
            {
                throw new IOException("Replay this event after the saga committed.");
            }
        }
    }

    public sealed class Probe : IEventHandler<Notice>
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<int> CancellationAttempts { get; } = new();
        public List<int> ValuesAtEntry { get; } = new();
        public List<string> Starts { get; } = new();
        public List<string> SubscriberAttempts { get; } = new();
        public List<bool> SubscriberSawDeletedRecord { get; } = new();
        public List<string> Delivered { get; } = new();

        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken token)
        {
            Delivered.Add(context.Message.Status);
            return Task.CompletedTask;
        }
    }
}
