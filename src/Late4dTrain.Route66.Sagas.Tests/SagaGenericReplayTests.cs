using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaGenericReplayTests
{
    [Theory]
    [InlineAutoData("version")]
    [InlineAutoData("assembly")]
    [InlineAutoData("token")]
    [InlineAutoData("outer")]
    public void ReplayRecognizesOnlyVersionChangesWithinGenericArguments(string change, Guid id)
    {
        var scenario = new Scenario();
        this.Given(_ => scenario.GivenAPendingGenericEventAsync(change, id))
            .When(_ => scenario.WhenReplayingAsync())
            .Then(_ => scenario.ThenOnlyTheRegisteredEventWasSent(change, id))
            .And(_ => scenario.ThenOnlyASuccessfulSendClearedTheBatchAsync(change))
            .BDDfy();
    }

    private sealed record Notice<T>(T Value) : IEvent;

    private sealed class Scenario : IEventHandler<Notice<List<Guid>>>
    {
        private readonly InMemorySagaStateStore _store = new();
        private readonly List<Guid> _sent = new();
        private StoredSagaState _pending = null!;
        private Exception? _failure;

        public async Task GivenAPendingGenericEventAsync(string change, Guid id)
        {
            var message = UnsentMessages.Event(new Notice<List<Guid>>([id]), new MessageMetadata(id.ToString(), "order", "start"),
                new MessageMetadata("start", "order", null).Identity.StorageKey);
            var version = $"Version={typeof(Guid).Assembly.GetName().Version}";
            message.Type.ShouldContain(version);
            message.Type = message.Type.Replace(version, "Version=1.0.0.0");
            message.Type = change switch
            {
                "assembly" => message.Type.Replace(typeof(Guid).Assembly.GetName().Name!, "OtherAssembly"),
                "token" => message.Type.Replace("PublicKeyToken=", "PublicKeyToken=00"),
                "outer" => message.Type + ", Version=1.0.0.0",
                _ => message.Type
            };
            var history = new SagaHistory { InstanceId = "one" }.Remember("start", new SagaSettings(100, "urn:shop", ["order"]));
            var pending = new SagaRecord(null, UnsentMessages.Append(null, [message]), history);
            await _store.InsertAsync("order", "one", pending);
            _pending = (await _store.FindAsync("order", "one"))!;
        }

        public async Task WhenReplayingAsync()
        {
            var services = new ServiceCollection();
            services.AddSingleton<IEventHandler<Notice<List<Guid>>>>(this);
            services.AddRoute66(routes => routes.UseDirect(direct => direct.Publish<Notice<List<Guid>>>()));
            await using var provider = services.BuildServiceProvider(validateScopes: true);
            _failure = await Record.ExceptionAsync(() => UnsentMessages.SendAndClearAsync(_store,
                provider.GetRequiredService<IRoute66Router>(), "order", "one", _pending, CancellationToken.None));
        }

        public void ThenOnlyTheRegisteredEventWasSent(string change, Guid id)
        {
            if (change == "version")
            {
                _failure.ShouldBeNull();
                _sent.ShouldHaveSingleItem().ShouldBe(id);
                return;
            }

            _failure.ShouldBeOfType<InvalidOperationException>();
            _sent.ShouldBeEmpty();
        }

        public async Task ThenOnlyASuccessfulSendClearedTheBatchAsync(string change)
        {
            var latest = await _store.FindAsync("order", "one");
            (latest is null).ShouldBe(change == "version");
            latest?.UnsentMessages.ShouldBe(_pending.UnsentMessages);
        }

        public Task HandleAsync(IMessageContext<Notice<List<Guid>>> context, CancellationToken token)
        {
            context.MessageId.ShouldBe(context.Message.Value.Single().ToString());
            _sent.AddRange(context.Message.Value);
            return Task.CompletedTask;
        }
    }
}
