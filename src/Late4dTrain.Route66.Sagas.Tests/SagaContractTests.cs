using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaContractTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavedContractFailuresDoNotExposeTheSnapshot(bool cancel)
    {
        var data = JsonSerializer.SerializeToElement(new { Customer = "private" });
        var error = Assert.Throws<JsonException>(() => SagaContracts.Materialize<RenamedEvent>(data,
            snapshot => throw (cancel ? new OperationCanceledException(snapshot.ToString()) : new FormatException(snapshot.ToString())),
            CancellationToken.None));
        error.ToString().ShouldNotContain("private");
        error.InnerException.ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WorkerCancellationStopsTheUpgradeEvenWhenTheConverterReturns(bool fail)
    {
        using var worker = new CancellationTokenSource();
        var error = Assert.Throws<OperationCanceledException>(() => SagaContracts.Materialize<RenamedEvent>(default, _ =>
        {
            worker.Cancel();
            return fail ? throw new FormatException("private") : new RenamedEvent(Guid.Empty);
        }, worker.Token));
        error.CancellationToken.ShouldBe(worker.Token);
        error.InnerException.ShouldBeNull();
    }

    [Theory]
    [InlineAutoData("legacy")]
    [InlineAutoData("wire")]
    [InlineAutoData("legacy-command")]
    [InlineAutoData("wire-command")]
    [InlineAutoData("no-map")]
    [InlineAutoData("future")]
    [InlineAutoData("wrong-kind")]
    [InlineAutoData("failed-conversion")]
    public void OnlyAnExplicitMappingCanReplaceAWithdrawnRoute(string mode, Guid id)
    {
        var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenAPreviousReleaseSnapshot(mode))
            .When(_ => scenario.WhenReplayingToTheReplacement(mode))
            .Then(_ => scenario.ThenOnlyKnownVersionsWereAcknowledged(mode))
            .BDDfy();
    }

    [Theory]
    [InlineData("ambiguous")]
    [InlineData("duplicate")]
    [InlineData("unregistered")]
    public async Task MappingsRequireAnUnambiguousRegisteredTarget(string mode)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.UseDirect(direct => direct.Publish<RenamedEvent>());
            routes.UseSagas(options =>
            {
                options.UseInMemoryStore();
                if (mode == "unregistered")
                {
                    options.MapSavedEvent<Start>("order.legacy");
                    return;
                }
                options.MapSavedEvent<RenamedEvent>(mode == "duplicate" ? "order.legacy" : "order.opened.v1");
                if (mode == "duplicate") options.MapSavedEvent<RenamedEvent>("order.legacy");
            });
        });
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<SagaRecoveryOperations>());
    }

    [Theory]
    [InlineAutoData("publish")]
    [InlineAutoData("deadline")]
    [InlineAutoData("unique")]
    public void OnlyTheSelectedWireNameMustIdentifyOneReplayPath(string operation, Guid id)
    {
        var scenario = new DirectScenario(operation, id);
        this.Given(_ => scenario.GivenTwoDirectTypesSharingAWireName())
            .When(_ => scenario.WhenTheSagaStarts())
            .Then(_ => scenario.ThenOnlyTheUniqueContractIsDelivered())
            .And(_ => scenario.AndNoUnrecoverableWorkWasSaved())
            .BDDfy();
    }

    private sealed class DirectScenario(string operation, Guid id) : IStartSagaHandler<State, Start>,
        IContinueSagaHandler<State, OldEvent>, IContinueSagaHandler<State, RenamedEvent>, IEventHandler<UniqueEvent>
    {
        private readonly InMemorySagaStateStore _store = new();
        private readonly ServiceCollection _services = new();
        private Exception? _error;
        private Guid? _delivery;

        public void GivenTwoDirectTypesSharingAWireName()
        {
            _services.AddSingleton(this);
            _services.AddSingleton<IEventHandler<UniqueEvent>>(this);
            _services.AddRoute66(routes =>
            {
                routes.UseDirect(direct =>
                {
                    direct.Publish<Start>();
                    direct.Publish<OldEvent>();
                    direct.Publish<RenamedEvent>();
                    direct.Publish<UniqueEvent>();
                });
                routes.UseSagas(options =>
                {
                    options.UseStore(_store);
                    options.Add<DirectScenario, State>().Named("orders").StartsWith<Start>(_ => "one")
                        .ContinuesWith<OldEvent>(_ => "one").ContinuesWith<RenamedEvent>(_ => "one");
                });
            });
        }

        public async Task WhenTheSagaStarts()
        {
            await using var provider = _services.BuildServiceProvider(validateScopes: true);
            _error = await Record.ExceptionAsync(() => provider.GetRequiredService<IEventRouter>().PublishAsync(new Start(id)));
        }

        public void ThenOnlyTheUniqueContractIsDelivered()
        {
            if (operation == "unique")
            {
                _error.ShouldBeNull();
                _delivery.ShouldBe(id);
                return;
            }
            _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("order.opened.v1");
            _delivery.ShouldBeNull();
        }

        public async Task AndNoUnrecoverableWorkWasSaved() => (await _store.FindAsync("orders", "one")).ShouldBeNull();

        public Task HandleAsync(ISagaContext<State, Start> context, CancellationToken token)
        {
            if (operation == "deadline")
            {
                context.SetDeadline("payment", DateTimeOffset.UnixEpoch, new OldEvent(id));
                return Task.CompletedTask;
            }
            context.Finish();
            return operation == "unique" ? context.PublishAsync(new UniqueEvent(id), token) : context.PublishAsync(new OldEvent(id), token);
        }

        public Task HandleAsync(ISagaContext<State, OldEvent> context, CancellationToken token) => Task.CompletedTask;
        public Task HandleAsync(ISagaContext<State, RenamedEvent> context, CancellationToken token) => Task.CompletedTask;

        public Task HandleAsync(IMessageContext<UniqueEvent> context, CancellationToken token)
        {
            _delivery = context.Message.Id;
            return Task.CompletedTask;
        }
    }

    private sealed record Start(Guid Id) : IEvent;

    private sealed record UniqueEvent(Guid Id) : IEvent;

    [MessageType("order.opened.v1")]
    internal sealed record OldEvent(Guid Id) : IEvent;

    [MessageType("order.opened.v1")]
    internal sealed record RenamedEvent(Guid Id) : IEvent;

    private sealed record RenamedCommand(Guid Id) : ICommand;

    private sealed class State { }

    private sealed class Workflow : IStartSagaHandler<State, Start>
    {
        public Task HandleAsync(ISagaContext<State, Start> context, CancellationToken token)
        {
            context.Finish();
            using var attributes = MessageScope.BeginEvent(new EventMetadata(DateTimeOffset.UnixEpoch, "board",
                "urn:order:v1", new Dictionary<string, string> { ["tenant"] = "shop" }, "order", 7));
            return context.PublishAsync(new OldEvent(context.Message.Id), token);
        }
    }

    internal sealed class Scenario(Guid id, ISagaStateStore? store = null) : IEventHandler<OldEvent>, IEventHandler<RenamedEvent>,
        ICommandHandler<RenamedCommand>
    {
        private readonly ISagaStateStore _store = store ?? new InMemorySagaStateStore();
        private readonly string _name = $"orders-{id:N}";
        private string _savedId = null!;
        private readonly List<(Guid Id, string MessageId)> _delivered = new();
        private EventMetadata? _event;
        private string _snapshot = null!;
        private int _conversions;

        public async Task GivenAnUndeliveredTerminalEvent()
        {
            var services = new ServiceCollection();
            services.AddSingleton<IEventHandler<OldEvent>>(this);
            services.AddRoute66(routes =>
            {
                routes.UseDirect(direct =>
                {
                    direct.Publish<Start>();
                    direct.Publish<OldEvent>();
                });
                routes.UseSagas(options =>
                {
                    options.UseStore(_store);
                    options.Add<Workflow, State>().Named(_name).StartsWith<Start>(_ => "one");
                });
            });
            await using var provider = services.BuildServiceProvider(validateScopes: true);
            await provider.GetRequiredService<IEventRouter>().PublishAsync(new Start(id));
            var stored = (await _store.FindAsync(_name, "one")).ShouldNotBeNull();
            stored.State.ShouldBeNull();
            var head = JsonSerializer.Deserialize<JsonElement>(stored.UnsentMessages!)[0];
            head.GetProperty("Type").GetString().ShouldBe("order.opened.v1");
            head.GetProperty("Version").GetInt32().ShouldBe(1);
            head.GetProperty("MessageId").GetString().ShouldBe(_savedId);
            var probe = provider.GetRequiredService<IWorkProbe>();
            var pending = (await probe.ReadAsync(DateTimeOffset.UtcNow.AddDays(1), default)).ShouldNotBeNull();
            pending.Due.ShouldBe(1);
            pending.OldestDue.ShouldNotBeNull();
            pending.Quarantined.ShouldBe(0);
            pending.Estimated.ShouldBeFalse();
            (await _store.FindAsync(_name, "one")).ShouldNotBeNull().Version.ShouldBe(stored.Version);
        }

        public async Task WhenThePublishingClassIsRenamed()
        {
            var services = new ServiceCollection();
            services.AddSingleton<IEventHandler<RenamedEvent>>(this);
            services.AddRoute66(routes =>
            {
                routes.UseDirect(direct => direct.Publish<RenamedEvent>());
                routes.UseSagas(options =>
                {
                    options.UseStore(_store);
                    options.Add<Workflow, State>().Named(_name).StartsWith<Start>(_ => "one");
                });
            });
            await using var provider = services.BuildServiceProvider(validateScopes: true);
            await provider.GetRequiredService<SagaRecoveryOperations>().DrainAsync();
        }

        public async Task ThenOnlyTheSavedIdentityWasPublished()
        {
            _delivered.ShouldHaveSingleItem().ShouldBe((id, _savedId));
            var metadata = _event.ShouldNotBeNull();
            metadata.OccurredAt.ShouldBe(DateTimeOffset.UnixEpoch);
            metadata.Schema.ShouldBe("urn:order:v1");
            metadata.Subject.ShouldBe("board");
            metadata.StreamKey.ShouldBe("order");
            metadata.Sequence.ShouldBe(7);
            metadata.Extensions["tenant"].ShouldBe("shop");
            (await _store.FindAsync(_name, "one")).ShouldBeNull();
        }

        public async Task GivenAPreviousReleaseSnapshot(string mode)
        {
            var assembly = typeof(Scenario).Assembly;
            using var reader = new StreamReader(assembly.GetManifestResourceStream(
                assembly.GetManifestResourceNames().Single(name => name.EndsWith("phase3-pending.json")))!);
            _snapshot = await reader.ReadToEndAsync();
            if (mode == "legacy-command")
            {
                _snapshot = _snapshot.Replace("\"event\"", "\"command\"");
            }
            else if (mode != "legacy")
            {
                var head = UnsentMessages.Read(_snapshot).Single();
                head.Type = "order.closed.v1";
                head.Version = mode == "future" ? 42 : 1;
                head.Event = new EventMetadata(DateTimeOffset.UnixEpoch);
                if (mode is "wrong-kind" or "wire-command") head.Kind = "command";
                _snapshot = JsonSerializer.Serialize(new[] { head });
            }
            await _store.InsertAsync(_name, "one", new SagaRecord(null, _snapshot,
                """{"InstanceId":"first","Owner":"urn:shop","MessageIds":["start"]}"""));
        }

        public async Task WhenReplayingToTheReplacement(string mode)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IEventHandler<RenamedEvent>>(this);
            services.AddSingleton<ICommandHandler<RenamedCommand>>(this);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:shop");
                routes.UseDirect(direct =>
                {
                    direct.Publish<RenamedEvent>();
                    direct.Send<RenamedCommand>();
                });
                routes.UseSagas(options =>
                {
                    options.UseStore(_store);
                    options.Add<Workflow, State>().Named(_name).StartsWith<Start>(_ => "one");
                    const string legacyName = "Shop.Changed`1[[Shop.Order, Shop.Contracts, Version=2.0.0.0, Culture=neutral, PublicKeyToken=null]], Shop.Events";
                    if (mode == "legacy-command")
                    {
                        options.MapLegacyCommand<RenamedCommand>(legacyName, data => new RenamedCommand(Upgrade(data).Id));
                    }
                    else if (mode == "wire-command")
                    {
                        options.MapSavedCommand<RenamedCommand>("order.closed.v1", data => new RenamedCommand(Upgrade(data).Id));
                    }
                    else if (mode == "legacy")
                    {
                        options.MapLegacyEvent<RenamedEvent>(legacyName, Upgrade);
                    }
                    else if (mode != "no-map")
                    {
                        options.MapSavedEvent<RenamedEvent>("order.closed.v1", Upgrade);
                    }
                });
            });
            await using var provider = services.BuildServiceProvider(validateScopes: true);
            await provider.GetRequiredService<SagaRecoveryOperations>().DrainAsync();

            RenamedEvent Upgrade(JsonElement document)
            {
                _conversions++;
                if (mode == "failed-conversion") throw new JsonException();
                return new RenamedEvent(document.GetProperty("Order").GetGuid());
            }
        }

        public async Task ThenOnlyKnownVersionsWereAcknowledged(string mode)
        {
            var saved = await _store.FindAsync(_name, "one");
            var known = mode is "legacy" or "wire" or "legacy-command" or "wire-command";
            _conversions.ShouldBe(known || mode == "failed-conversion" ? 1 : 0);
            if (known)
            {
                _delivered.ShouldHaveSingleItem().ShouldBe((Guid.Parse("5732cd4e-5971-4b6f-81fb-0430c6016941"), "saved-v1"));
                _event.ShouldNotBeNull().OccurredAt.ShouldBe(mode is "wire" or "wire-command" ? DateTimeOffset.UnixEpoch : null);
                saved.ShouldBeNull();
            }
            else
            {
                _delivered.ShouldBeEmpty();
                saved.ShouldNotBeNull().UnsentMessages.ShouldBe(_snapshot);
            }
        }

        public Task HandleAsync(IMessageContext<OldEvent> context, CancellationToken token)
        {
            _savedId = context.MessageId;
            throw new IOException();
        }

        Task ICommandHandler<RenamedCommand>.HandleAsync(IMessageContext<RenamedCommand> context, CancellationToken token)
        {
            _event = ((IMessageMetadataContext)context).Metadata.Event;
            _delivered.Add((context.Message.Id, context.MessageId));
            return Task.CompletedTask;
        }

        public Task HandleAsync(IMessageContext<RenamedEvent> context, CancellationToken token)
        {
            _event = ((IMessageMetadataContext)context).Metadata.Event;
            _delivered.Add((context.Message.Id, context.MessageId));
            return Task.CompletedTask;
        }
    }
}
