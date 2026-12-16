using System.Text.Json;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Sagas;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Inbox.Tests;

public class MixedSubscriberReceiptTests
{
    [Fact]
    public async Task ADecoratedSagaCommandCanDrainItsPendingSendBehindAnInboxReceipt()
    {
        var services = new ServiceCollection();
        var recorder = new Recorder();
        services.AddSingleton<ICommandHandler<Reserve>>(recorder);
        services.AddRoute66(routes =>
        {
            routes.UseDirect(direct =>
            {
                direct.Send<Submit>();
                direct.Send<Reserve>();
            });
            routes.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<CommandSaga, State>().Named("command").StartsWith<Submit>(_ => "one");
            });
            routes.UseInbox(inbox =>
            {
                inbox.For<Submit>();
                inbox.UseInMemoryStore();
            });
        });
        var adapter = services.Single(d => d.ServiceType == typeof(ICommandHandler<Submit>));
        services.Remove(adapter);
        services.AddTransient<ICommandHandler<Submit>>(provider => new CommandDecorator(recorder,
            (ICommandHandler<Submit>)ActivatorUtilities.CreateInstance(provider, adapter.ImplementationType!)));
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var router = provider.GetRequiredService<ICommandRouter>();
        var store = provider.GetRequiredService<ISagaStateStore>();
        using var identity = MessageScope.BeginSendingAs(new MessageMetadata("command", "conversation", null));

        await router.SendAsync(new Submit());
        Assert.NotNull((await store.FindAsync("command", "one"))!.UnsentMessages);
        await router.SendAsync(new Submit());
        Assert.Null((await store.FindAsync("command", "one"))!.UnsentMessages);
        Assert.Equal(new[] { "decorator", "reserve", "reserve" }, recorder.Steps);
        Assert.Single(recorder.CommandIds.Distinct());
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task RedeliverySkipsOrdinarySubscribersButRetriesTheSavedSagaCommand(
        bool useOutbox, bool viaBroker, bool terminal)
    {
        var recorder = new Recorder();
        // Build the provider without starting any hosted resender.
        await using var provider = Build(recorder, useOutbox);
        var store = provider.GetRequiredService<ISagaStateStore>();
        var submitted = new Submitted("order-1", terminal);
        var envelope = new MessageEnvelope("submitted-1", "urn:orders", "submitted", DateTimeOffset.UtcNow,
            "application/json", "conversation", null, JsonSerializer.SerializeToUtf8Bytes(submitted));
        var cache = new HandledCache();
        var receiver = new ReceivedMessageProcessor(
            new Dictionary<string, Type> { ["submitted"] = typeof(Submitted) },
            new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>(), cache);

        async Task DeliverAsync()
        {
            if (viaBroker)
            {
                Assert.True((await receiver.ProcessAsync(envelope)).IsHandled);
                return;
            }

            using var identity = MessageScope.BeginSendingAs(new MessageMetadata(envelope.Id, envelope.CorrelationId, null));
            await provider.GetRequiredService<IEventRouter>().PublishAsync(submitted);
        }

        await DeliverAsync();

        var firstDelivery = new[] { "before", "saga", "reserve", "after" };
        Assert.Equal(firstDelivery, recorder.Steps);
        var commandId = Assert.Single(recorder.CommandIds);
        Assert.NotEqual(envelope.Id, commandId);
        var pending = await store.FindAsync("checkout", submitted.OrderId);
        Assert.NotNull(pending);
        Assert.Equal(terminal, pending.State is null);
        Assert.NotNull(pending.UnsentMessages);
        Assert.Contains(commandId, pending.UnsentMessages);

        // Even a cache entry left by a previous deployment must not hide pending saga work.
        cache.Handled = true;
        await DeliverAsync();

        var drained = await store.FindAsync("checkout", submitted.OrderId);
        if (terminal)
        {
            Assert.Null(drained);
        }
        else
        {
            Assert.NotNull(drained);
            Assert.Null(drained.UnsentMessages);
            Assert.Equal(1, JsonSerializer.Deserialize<State>(drained.State!)!.Runs);
            await DeliverAsync();
        }

        Assert.Equal(firstDelivery.Append("reserve"), recorder.Steps);
        Assert.Equal(new[] { commandId, commandId }, recorder.CommandIds);
        Assert.Equal(new[] { envelope.Id, envelope.Id }, recorder.CausationIds);
        Assert.Equal(submitted.OrderId, Assert.Single(recorder.Reservations));
        Assert.Equal(0, cache.Reads);
        Assert.Equal(0, cache.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecoratedEventRecoversOnlySavedMessagesAfterTheOrdinaryReceiptCommits(bool useOutbox)
    {
        var recorder = new Recorder();
        await using var provider = Build(recorder, useOutbox, decorate: true);
        var cache = new HandledCache();
        var receiver = new ReceivedMessageProcessor(
            new Dictionary<string, Type> { ["submitted"] = typeof(Submitted) },
            new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>(), cache);
        var submitted = new Submitted("decorated", true);
        var envelope = new MessageEnvelope("submitted-4", "urn:orders", "submitted", DateTimeOffset.UtcNow,
            "application/json", "conversation", null, JsonSerializer.SerializeToUtf8Bytes(submitted));

        Assert.True((await receiver.ProcessAsync(envelope)).IsHandled);
        var store = provider.GetRequiredService<ISagaStateStore>();
        Assert.NotNull((await store.FindAsync("checkout", submitted.OrderId))!.UnsentMessages);
        cache.Handled = true;
        Assert.True((await receiver.ProcessAsync(envelope)).IsHandled);
        Assert.Null(await store.FindAsync("checkout", submitted.OrderId));
        // A duplicate cannot bypass the decorator to start a new saga after deletion.
        Assert.True((await receiver.ProcessAsync(envelope)).IsHandled);
        Assert.Equal(new[] { "before", "decorator", "saga", "reserve", "after", "reserve" }, recorder.Steps);
        Assert.Single(recorder.CommandIds.Distinct());
        Assert.Equal(submitted.OrderId, Assert.Single(recorder.Reservations));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecoratedRecoveryDoesNotDrainANewerSagaWithTheSameKeyAndADifferentProducer(bool useOutbox)
    {
        var recorder = new Recorder { FailuresRemaining = 0 };
        await using var provider = Build(recorder, useOutbox, decorate: true);
        var store = provider.GetRequiredService<ISagaStateStore>();
        var receiver = new ReceivedMessageProcessor(
            new Dictionary<string, Type> { ["submitted"] = typeof(Submitted) },
            new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>());
        var submitted = new Submitted("reused-key", true);
        var data = JsonSerializer.SerializeToUtf8Bytes(submitted);
        MessageEnvelope From(string source) => new("same-id", source, "submitted", DateTimeOffset.UtcNow,
            "application/json", "conversation", null, data);

        Assert.True((await receiver.ProcessAsync(From("urn:first"))).IsHandled);
        Assert.Null(await store.FindAsync("checkout", submitted.OrderId));
        recorder.FailuresRemaining = 1;
        Assert.True((await receiver.ProcessAsync(From("urn:second"))).IsHandled);
        var pending = (await store.FindAsync("checkout", submitted.OrderId))!.UnsentMessages;
        Assert.NotNull(pending);

        Assert.True((await receiver.ProcessAsync(From("urn:first"))).IsHandled);
        Assert.Equal(pending, (await store.FindAsync("checkout", submitted.OrderId))!.UnsentMessages);
        Assert.Equal(2, recorder.CommandIds.Count);
        Assert.True((await receiver.ProcessAsync(From("urn:second"))).IsHandled);
        Assert.Null(await store.FindAsync("checkout", submitted.OrderId));
        Assert.Equal(3, recorder.CommandIds.Count);
        Assert.Equal(recorder.CommandIds[1], recorder.CommandIds[2]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherFailureDuringRedeliveryKeepsTheSagaPendingAndTheOrdinaryReceiptCommitted(bool useOutbox)
    {
        var recorder = new Recorder { FailuresRemaining = 2 };
        await using var provider = Build(recorder, useOutbox);
        var store = provider.GetRequiredService<ISagaStateStore>();
        var router = provider.GetRequiredService<IEventRouter>();
        var submitted = new Submitted("order-2", false);
        async Task DeliverAsync()
        {
            using var identity = MessageScope.BeginSendingAs(new MessageMetadata("submitted-2", "conversation", null));
            await router.PublishAsync(submitted);
        }

        await DeliverAsync();
        await Assert.ThrowsAsync<IOException>(DeliverAsync);
        Assert.NotNull((await store.FindAsync("checkout", submitted.OrderId))!.UnsentMessages);
        await DeliverAsync();

        Assert.Null((await store.FindAsync("checkout", submitted.OrderId))!.UnsentMessages);
        Assert.Equal(new[] { "before", "saga", "reserve", "after", "reserve", "reserve" }, recorder.Steps);
        Assert.Single(recorder.CommandIds.Distinct());
        Assert.Equal(submitted.OrderId, Assert.Single(recorder.Reservations));
    }

    [Fact]
    public async Task AnOutboxEventWithoutASagaStillUsesTheBrokerCache()
    {
        var recorder = new Recorder();
        var services = new ServiceCollection();
        services.AddSingleton<IEventHandler<Submitted>>(new Subscriber(recorder, "ordinary"));
        services.AddRoute66(routes => routes.UseOutbox(options => options.UseInMemoryStore()));
        await using var provider = services.BuildServiceProvider();
        var cache = new HandledCache();
        var receiver = new ReceivedMessageProcessor(
            new Dictionary<string, Type> { ["submitted"] = typeof(Submitted) },
            new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>(), cache);
        var envelope = new MessageEnvelope("submitted-3", "urn:orders", "submitted", DateTimeOffset.UtcNow,
            "application/json", "conversation", null, JsonSerializer.SerializeToUtf8Bytes(new Submitted("order-3", false)));

        Assert.True((await receiver.ProcessAsync(envelope)).IsHandled);
        Assert.True((await receiver.ProcessAsync(envelope)).IsHandled);

        Assert.Equal(2, cache.Reads);
        Assert.Equal(1, cache.Writes);
        Assert.Equal("ordinary", Assert.Single(recorder.Steps));
    }

    private static ServiceProvider Build(Recorder recorder, bool useOutbox, bool decorate = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        services.AddSingleton<ICommandHandler<Reserve>>(recorder);
        services.AddSingleton<IEventHandler<Submitted>>(new Subscriber(recorder, "before"));
        services.AddRoute66(routes =>
        {
            routes.UseDirect(direct =>
            {
                direct.Publish<Submitted>();
                direct.Send<Reserve>();
            });
            routes.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<Checkout, State>().Named("checkout").StartsWith<Submitted>(message => message.OrderId);
            });
            if (useOutbox)
            {
                routes.UseOutbox(options =>
                {
                    options.For<Submitted>();
                    options.UseInMemoryStore();
                });
            }
            else
            {
                routes.UseInbox(options =>
                {
                    options.For<Submitted>();
                    options.UseInMemoryStore();
                });
            }
        });
        if (decorate)
        {
            var adapter = services.Last(d => d.ServiceType == typeof(IEventHandler<Submitted>));
            services.Remove(adapter);
            services.AddTransient<IEventHandler<Submitted>>(provider => new Decorator(recorder,
                (IEventHandler<Submitted>)ActivatorUtilities.CreateInstance(provider, adapter.ImplementationType!)));
            // A later registration sees only the decorator's public interface.
            services.AddRoute66(_ => { });
        }
        services.AddSingleton<IEventHandler<Submitted>>(new Subscriber(recorder, "after"));
        return services.BuildServiceProvider(validateScopes: true);
    }

    public sealed record Submitted(string OrderId, bool Terminal) : IEvent;
    public sealed record Submit : ICommand;
    public sealed record Reserve(string OrderId) : ICommand;
    public sealed class State
    {
        public int Runs { get; set; }
    }

    public sealed class CommandSaga : IStartSagaHandler<State, Submit>
    {
        public Task HandleAsync(ISagaContext<State, Submit> context, CancellationToken token) =>
            context.SendAsync(new Reserve("one"), token);
    }

    private sealed class CommandDecorator(Recorder recorder, ICommandHandler<Submit> inner) : ICommandHandler<Submit>
    {
        public Task HandleAsync(IMessageContext<Submit> context, CancellationToken token)
        {
            recorder.Steps.Add("decorator");
            return inner.HandleAsync(context, token);
        }
    }

    private sealed class Decorator(Recorder recorder, IEventHandler<Submitted> inner) : IEventHandler<Submitted>
    {
        public Task HandleAsync(IMessageContext<Submitted> context, CancellationToken token)
        {
            recorder.Steps.Add("decorator");
            // A wrapper has only the public context fields. The original producer
            // source must still distinguish broker deliveries with the same ID.
            var metadata = new MessageMetadata(context.MessageId, context.CorrelationId, context.CausationId);
            return inner.HandleAsync(new MessageContext<Submitted>(context.Message, metadata, context), token);
        }
    }

    private sealed class Subscriber(Recorder recorder, string name) : IEventHandler<Submitted>
    {
        public Task HandleAsync(IMessageContext<Submitted> context, CancellationToken token)
        {
            recorder.Steps.Add(name);
            return Task.CompletedTask;
        }
    }

    public sealed class Checkout(Recorder recorder) : IStartSagaHandler<State, Submitted>
    {
        public Task HandleAsync(ISagaContext<State, Submitted> context, CancellationToken token)
        {
            recorder.Steps.Add("saga");
            context.State.Runs++;
            if (context.Message.Terminal)
            {
                context.Finish();
            }

            return context.SendAsync(new Reserve(context.Message.OrderId), token);
        }
    }

    public sealed class Recorder : ICommandHandler<Reserve>
    {
        public int FailuresRemaining { get; set; } = 1;
        public List<string> Steps { get; } = new();
        public List<string> CommandIds { get; } = new();
        public List<string?> CausationIds { get; } = new();
        public List<string> Reservations { get; } = new();

        public Task HandleAsync(IMessageContext<Reserve> context, CancellationToken token)
        {
            Steps.Add("reserve");
            CommandIds.Add(context.MessageId);
            CausationIds.Add(context.CausationId);
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new IOException("Reservation failed after the saga saved.");
            }

            Reservations.Add(context.Message.OrderId);
            return Task.CompletedTask;
        }
    }

    private sealed class HandledCache : IHandledMessageStore
    {
        public bool Handled { get; set; }
        public int Reads { get; private set; }
        public int Writes { get; private set; }

        public Task<bool> WasHandledAsync(string messageId, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(Handled);
        }

        public Task RememberAsync(string messageId, CancellationToken cancellationToken)
        {
            Writes++;
            Handled = true;
            return Task.CompletedTask;
        }
    }
}
