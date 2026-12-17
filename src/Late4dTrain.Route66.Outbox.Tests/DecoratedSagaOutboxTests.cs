using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Sagas;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Late4dTrain.Route66.Outbox.Tests;

public class DecoratedSagaOutboxTests
{
    private readonly Recorder _recorder = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryRollback_PreservesTheDecoratedSagasSendAndDiscardsSurroundingSends(bool useEvent)
    {
        await using var services = Build();
        var store = services.GetRequiredService<ISagaStateStore>();

        await Assert.ThrowsAsync<OrdinaryHandlerException>(() => DeliverAsync(services, useEvent));

        var saga = Assert.Single(_recorder.Deliveries);
        Assert.Equal("saga", saga.Text);
        Assert.Equal("incoming", saga.Cause);
        Assert.Equal("conversation", saga.Correlation);
        Assert.Null((await store.FindAsync("orders", "one"))!.UnsentMessages);
        Assert.Equal(0, await services.GetRequiredService<OutboxDispatcher>().DrainAsync());

        _recorder.AbortOrdinary = false;
        await DeliverAsync(services, useEvent);

        _recorder.Deliveries.Select(d => d.Text).ShouldBe(new[] { "saga", "before", "after" });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecoratedSaga_RetriesItsPendingSendEvenWhenTheOrdinaryOutboxRollsBackAgain(bool useEvent)
    {
        _recorder.FailSagaSend = true;
        await using var services = Build();
        var store = services.GetRequiredService<ISagaStateStore>();

        await Assert.ThrowsAsync<OrdinaryHandlerException>(() => DeliverAsync(services, useEvent));

        var failed = Assert.Single(_recorder.Deliveries);
        Assert.Equal("saga", failed.Text);
        (await store.FindAsync("orders", "one"))!.UnsentMessages!.ShouldContain(failed.Id, Case.Sensitive);
        Assert.Equal(0, await services.GetRequiredService<OutboxDispatcher>().DrainAsync());
        Assert.Single(_recorder.Deliveries);

        _recorder.FailSagaSend = false;
        await Assert.ThrowsAsync<OrdinaryHandlerException>(() => DeliverAsync(services, useEvent));

        _recorder.Deliveries.ShouldBe(new[] { failed, failed });
        Assert.Null((await store.FindAsync("orders", "one"))!.UnsentMessages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryCommit_AllowsRedeliveryToRetryOnlyTheDecoratedSagasPendingSend(bool useEvent)
    {
        _recorder.AbortOrdinary = false;
        _recorder.FailSagaSend = true;
        await using var services = Build();
        var store = services.GetRequiredService<ISagaStateStore>();

        await DeliverAsync(services, useEvent);

        _recorder.Deliveries.Select(d => d.Text).ShouldBe(new[] { "saga", "before", "after" });
        var failed = _recorder.Deliveries[0];
        (await store.FindAsync("orders", "one"))!.UnsentMessages!.ShouldContain(failed.Id, Case.Sensitive);

        _recorder.FailSagaSend = false;
        await DeliverAsync(services, useEvent);

        _recorder.Deliveries.Select(d => d.Text).ShouldBe(new[] { "saga", "before", "after", "saga" });
        Assert.Equal(failed, _recorder.Deliveries[^1]);
        Assert.Null((await store.FindAsync("orders", "one"))!.UnsentMessages);
    }

    private static async Task DeliverAsync(IServiceProvider services, bool useEvent)
    {
        using var identity = MessageScope.BeginSendingAs(new MessageMetadata("incoming", "conversation", null));
        var router = services.GetRequiredService<IRoute66Router>();
        if (useEvent)
        {
            await router.PublishAsync(new Opened());
        }
        else
        {
            await router.SendAsync(new Open());
        }
    }

    private ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ICommandHandler<Reserve>>(_recorder);
        services.AddSingleton<IEventHandler<Notice>>(_recorder);
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:orders");
            routes.UseDirect(direct =>
            {
                direct.Send<Open>();
                direct.Publish<Opened>();
                direct.Send<Reserve>();
                direct.Publish<Notice>();
            });
            routes.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<OrderSaga, State>().Named("orders")
                    .StartsWith<Open>(_ => "one")
                    .StartsWith<Opened>(_ => "one");
            });
            routes.UseOutbox(options =>
            {
                options.For<Open>();
                options.For<Opened>();
                options.UseInMemoryStore();
            });
        });

        Decorate<ICommandHandler<Open>>(services, inner => new CommandDecorator(inner, _recorder));
        Decorate<IEventHandler<Opened>>(services, inner => new EventDecorator(inner));
        services.AddSingleton<IEventHandler<Opened>>(_recorder);
        return services.BuildServiceProvider(validateScopes: true);
    }

    // Wrap the real adapter through its public handler interface, hiding its internal saga marker.
    private static void Decorate<T>(IServiceCollection services, Func<T, T> wrap) where T : class
    {
        var adapter = services.Single(descriptor => descriptor.ServiceType == typeof(T));
        services.Remove(adapter);
        services.AddTransient<T>(provider => wrap((T)ActivatorUtilities.CreateInstance(provider, adapter.ImplementationType!)));
    }

    public sealed record Open : ICommand;
    public sealed record Opened : IEvent;
    public sealed record Reserve : ICommand;
    public sealed record Notice(string Text) : IEvent;
    public sealed class State { }

    public sealed class OrderSaga : IStartSagaHandler<State, Open>, IStartSagaHandler<State, Opened>
    {
        public Task HandleAsync(ISagaContext<State, Open> context, CancellationToken token) =>
            context.SendAsync(new Reserve(), token);

        public Task HandleAsync(ISagaContext<State, Opened> context, CancellationToken token) =>
            context.PublishAsync(new Notice("saga"), token);
    }

    private sealed class CommandDecorator(ICommandHandler<Open> inner, Recorder recorder) : ICommandHandler<Open>
    {
        public async Task HandleAsync(IMessageContext<Open> context, CancellationToken token)
        {
            await context.PublishAsync(new Notice("before"), token);
            await inner.HandleAsync(context, token);
            await recorder.AfterAsync(context, token);
        }
    }

    private sealed class EventDecorator(IEventHandler<Opened> inner) : IEventHandler<Opened>
    {
        public async Task HandleAsync(IMessageContext<Opened> context, CancellationToken token)
        {
            await context.PublishAsync(new Notice("before"), token);
            await inner.HandleAsync(context, token);
        }
    }

    private sealed record Delivery(string Text, string Id, string Correlation, string? Cause);
    private sealed class OrdinaryHandlerException : Exception { }

    private sealed class Recorder : ICommandHandler<Reserve>, IEventHandler<Notice>, IEventHandler<Opened>
    {
        public List<Delivery> Deliveries { get; } = new();
        public bool FailSagaSend { get; set; }
        public bool AbortOrdinary { get; set; } = true;

        public Task HandleAsync(IMessageContext<Reserve> context, CancellationToken token) => Record("saga", context);

        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken token) => Record(context.Message.Text, context);

        public Task HandleAsync(IMessageContext<Opened> context, CancellationToken token) => AfterAsync(context, token);

        public async Task AfterAsync(IMessageContext context, CancellationToken token)
        {
            await context.PublishAsync(new Notice("after"), token);
            if (AbortOrdinary)
            {
                throw new OrdinaryHandlerException();
            }
        }

        private Task Record(string text, IMessageContext context)
        {
            Deliveries.Add(new Delivery(text, context.MessageId, context.CorrelationId, context.CausationId));
            if (text == "saga" && FailSagaSend)
            {
                throw new IOException("Saga destination unavailable");
            }

            return Task.CompletedTask;
        }
    }
}
