using System.Text.Json;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaInstanceRetryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWaitingContinuationStaysBoundToTheInstanceSeenBeforeDrainingAnOldOutbox(bool replace)
    {
        await using var provider = Build();
        var router = provider.GetRequiredService<IEventRouter>();
        var store = provider.GetRequiredService<ISagaStateStore>();
        var pending = UnsentMessages.Append(null, [UnsentMessages.Event(new Reminder(replace),
            new MessageMetadata("reminder", "test", "open"))]);
        await store.InsertAsync("test", "key", new SagaRecord("""{"Generation":1}""", pending, """["open"]"""));

        await router.PublishAsync(new Increment());

        var stored = await store.FindAsync("test", "key");
        stored!.UnsentMessages.Should().BeNull();
        var state = JsonSerializer.Deserialize<State>(stored.State!)!;
        state.Generation.Should().Be(replace ? 2 : 1);
        state.Changes.Should().Be(replace ? 0 : 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStaleStepCannotDeleteOrUpdateAReplacementUnderTheSameKey(bool cancel)
    {
        await using var provider = Build();
        var router = provider.GetRequiredService<IEventRouter>();
        var gate = provider.GetRequiredService<Gate>();
        var store = provider.GetRequiredService<ISagaStateStore>();

        await router.PublishAsync(new Open(1));
        var oldStep = router.PublishAsync(new Change(cancel));
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await router.PublishAsync(new Close());
        await router.PublishAsync(new Open(2));
        var replacement = await store.FindAsync("test", "key");

        gate.Release.SetResult();
        await oldStep;

        gate.Runs.Should().Equal(1);
        var current = await store.FindAsync("test", "key");
        current.Should().BeEquivalentTo(replacement);
        JsonSerializer.Deserialize<State>(current!.State!)!.Generation.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConcurrentUpdateToTheSameInstanceStillRetriesAfterHistoryEviction(bool legacy)
    {
        await using var provider = Build();
        var router = provider.GetRequiredService<IEventRouter>();
        var gate = provider.GetRequiredService<Gate>();
        var store = provider.GetRequiredService<ISagaStateStore>();

        if (legacy)
        {
            await store.InsertAsync("test", "key", new SagaRecord("""{"Generation":1}""", null, """["already-seen"]"""));
            using (MessageScope.BeginSendingAs(new MessageMetadata("already-seen", "test", null)))
            {
                await router.PublishAsync(new Increment());
            }
        }
        else
        {
            await router.PublishAsync(new Open(1));
        }

        var pending = router.PublishAsync(new Change(false));
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await router.PublishAsync(new Increment());
        gate.Release.SetResult();
        await pending;

        gate.Runs.Should().Equal(1, 1);
        var current = await store.FindAsync("test", "key");
        JsonSerializer.Deserialize<State>(current!.State!)!.Changes.Should().Be(2);
        SagaHistory.Read(current).MessageIds.Should().ContainSingle();
    }

    private static ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddSingleton<Gate>();
        services.AddRoute66(routes =>
        {
            routes.UseDirect(direct =>
            {
                direct.Publish<Open>();
                direct.Publish<Close>();
                direct.Publish<Change>();
                direct.Publish<Increment>();
                direct.Receive<Reminder>().WithHandler<ReminderHandler>();
            });
            routes.UseSagas(sagas =>
            {
                sagas.HandledMessageIdsToKeep = 1;
                sagas.UseInMemoryStore();
                sagas.Add<Workflow, State>().Named("test")
                    .StartsWith<Open>(_ => "key")
                    .EndsWith<Close>(_ => "key")
                    .ContinuesWith<Change>(_ => "key")
                    .ContinuesWith<Increment>(_ => "key");
            });
        });
        return services.BuildServiceProvider();
    }

    public sealed record Open(int Generation) : IEvent;
    public sealed record Change(bool Cancel) : IEvent;
    public sealed record Close : IEvent;
    public sealed record Increment : IEvent;
    public sealed record Reminder(bool Replace) : IEvent;

    public sealed class ReminderHandler : IEventHandler<Reminder>
    {
        public async Task HandleAsync(IMessageContext<Reminder> context, CancellationToken token)
        {
            if (context.Message.Replace)
            {
                await context.PublishAsync(new Close(), token);
                await context.PublishAsync(new Open(2), token);
            }
        }
    }

    public sealed class State
    {
        public int Generation { get; set; }
        public int Changes { get; set; }
    }

    public sealed class Gate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<int> Runs { get; } = new();
    }

    public sealed class Workflow(Gate gate) : IStartSagaHandler<State, Open>, IEndSagaHandler<State, Close>,
        IContinueSagaHandler<State, Change>, IContinueSagaHandler<State, Increment>
    {
        public Task HandleAsync(ISagaContext<State, Open> context, CancellationToken token)
        {
            context.State.Generation = context.Message.Generation;
            return Task.CompletedTask;
        }

        public Task HandleAsync(ISagaContext<State, Close> context, CancellationToken token) => Task.CompletedTask;

        public Task HandleAsync(ISagaContext<State, Increment> context, CancellationToken token)
        {
            context.State.Changes++;
            return Task.CompletedTask;
        }

        public async Task HandleAsync(ISagaContext<State, Change> context, CancellationToken token)
        {
            gate.Runs.Add(context.State.Generation);
            gate.Entered.TrySetResult();
            await gate.Release.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            if (context.Message.Cancel)
            {
                context.Cancel();
            }
            else
            {
                context.State.Changes++;
            }
        }
    }
}
