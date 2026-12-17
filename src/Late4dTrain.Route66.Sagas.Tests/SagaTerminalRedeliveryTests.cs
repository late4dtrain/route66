using System.Text.Json;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaTerminalRedeliveryTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RedeliveringACompletedStartRetriesItsFinalEventWithoutStartingAgain(bool cancel, bool viaBroker)
    {
        var recorder = new Recorder();
        await using var provider = Build(recorder);
        var store = provider.GetRequiredService<ISagaStateStore>();
        var router = provider.GetRequiredService<ICommandRouter>();
        // Exercise the broker's producer-aware identity without a separate handled-message cache.
        var receiver = new ReceivedMessageProcessor(
            new Dictionary<string, Type> { ["checkout.start"] = typeof(Start) },
            new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>());
        var start = new Start("order-1", cancel);

        async Task DeliverAsync(string id)
        {
            if (viaBroker)
            {
                var envelope = new MessageEnvelope(id, "urn:orders", "checkout.start", DateTimeOffset.UtcNow,
                    "application/json", "conversation", null, JsonSerializer.SerializeToUtf8Bytes(start));
                (await receiver.ProcessAsync(envelope)).IsHandled.ShouldBeTrue();
                return;
            }

            using (MessageScope.BeginSendingAs(new MessageMetadata(id, "conversation", null)))
            {
                await router.SendAsync(start);
            }
        }

        await DeliverAsync("start-1");
        var pending = await store.FindAsync("checkout", start.OrderId);
        pending!.State.ShouldBeNull();
        var originalId = recorder.Attempts.ShouldHaveSingleItem();
        pending.UnsentMessages!.ShouldContain(originalId, Case.Sensitive);
        recorder.Delivered.ShouldBeEmpty();

        await DeliverAsync("start-1");
        recorder.Starts.ShouldBe(new[] { "start-1" });
        recorder.Attempts.ShouldBe(new[] { originalId, originalId });
        recorder.Delivered.ShouldBe(new[] { new Closed(cancel) });
        (await store.FindAsync("checkout", start.OrderId)).ShouldBeNull();

        await DeliverAsync("start-2");
        recorder.Starts.ShouldBe(new[] { "start-1", "start-2" });
        recorder.Attempts.Count.ShouldBe(3);
        recorder.Attempts[2].ShouldNotBe(originalId);
        recorder.Delivered.ShouldBe(new[] { new Closed(cancel), new Closed(cancel) });
        (await store.FindAsync("checkout", start.OrderId)).ShouldBeNull();
    }

    [Fact]
    public async Task ATerminalRecordSurvivesRestartAndRedeliveryWithItsOriginalIdentities()
    {
        var store = new InMemorySagaStateStore();
        var recorder = new Recorder();
        await StartAndFailAsync(store, recorder);
        await RedeliverAfterRestartAsync(store, recorder);
    }

    internal static async Task<StoredSagaState> StartAndFailAsync(ISagaStateStore store, Recorder recorder)
    {
        await using var provider = Build(recorder, store, useTimestamp: true);
        await DeliverTimedStartAsync(provider);
        var pending = (await store.FindAsync("checkout", SagaKeyFormat.Default.Format(SagaKeyFormatTests.First))).ShouldNotBeNull();
        pending.State.ShouldBeNull();
        pending.UnsentMessages.ShouldNotBeNull().ShouldContain(recorder.Attempts.ShouldHaveSingleItem());
        pending.HandledMessageIds.ShouldNotBeNull();
        return pending;
    }

    internal static async Task RedeliverAfterRestartAsync(ISagaStateStore store, Recorder recorder)
    {
        await using var provider = Build(recorder, store, useTimestamp: true);
        var originalId = recorder.Attempts.ShouldHaveSingleItem();
        await DeliverTimedStartAsync(provider);
        recorder.Starts.ShouldBe(new[] { "start-1" });
        recorder.Attempts.ShouldBe(new[] { originalId, originalId });
        recorder.Delivered.ShouldBe(new[] { new Closed(false) });
        (await store.FindAsync("checkout", SagaKeyFormat.Default.Format(SagaKeyFormatTests.First))).ShouldBeNull();
    }

    private static async Task DeliverTimedStartAsync(IServiceProvider provider)
    {
        using var scope = MessageScope.BeginSendingAs(new MessageMetadata("start-1", "conversation", null));
        await provider.GetRequiredService<ICommandRouter>().SendAsync(new Start("order-1", false, SagaKeyFormatTests.First));
    }

    private static ServiceProvider Build(Recorder recorder, ISagaStateStore? store = null, bool useTimestamp = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        services.AddSingleton<IEventHandler<Closed>>(recorder);
        services.AddRoute66(routes =>
        {
            routes.UseDirect(direct =>
            {
                direct.Send<Start>();
                direct.Publish<Closed>();
            });
            routes.UseSagas(sagas =>
            {
                sagas.UseStore(store ?? new InMemorySagaStateStore());
                sagas.Add<Checkout, State>().Named("checkout")
                    .StartsWith<Start>(message => useTimestamp ? message.Timestamp!.Value : message.OrderId);
            });
        });
        return services.BuildServiceProvider();
    }

    public sealed record Start(string OrderId, bool Cancel, DateTime? Timestamp = null) : ICommand;
    public sealed record Closed(bool Cancelled) : IEvent;
    public sealed class State { }

    public sealed class Checkout(Recorder recorder) : IStartSagaHandler<State, Start>
    {
        public Task HandleAsync(ISagaContext<State, Start> context, CancellationToken cancellationToken)
        {
            recorder.Starts.Add(context.MessageId);
            if (context.Message.Cancel)
            {
                context.Cancel();
            }
            else
            {
                context.Finish();
            }

            return context.PublishAsync(new Closed(context.IsCancelled), cancellationToken);
        }
    }

    public sealed class Recorder : IEventHandler<Closed>
    {
        public List<string> Starts { get; } = new();
        public List<string> Attempts { get; } = new();
        public List<Closed> Delivered { get; } = new();

        public Task HandleAsync(IMessageContext<Closed> context, CancellationToken cancellationToken)
        {
            Attempts.Add(context.MessageId);
            if (Attempts.Count == 1)
            {
                throw new InvalidOperationException("First delivery failed.");
            }

            Delivered.Add(context.Message);
            return Task.CompletedTask;
        }
    }
}
