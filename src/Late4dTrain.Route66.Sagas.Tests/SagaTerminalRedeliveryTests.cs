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

    private static ServiceProvider Build(Recorder recorder)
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
                sagas.UseInMemoryStore();
                sagas.Add<Checkout, State>().Named("checkout").StartsWith<Start>(message => message.OrderId);
            });
        });
        return services.BuildServiceProvider();
    }

    public sealed record Start(string OrderId, bool Cancel) : ICommand;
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
