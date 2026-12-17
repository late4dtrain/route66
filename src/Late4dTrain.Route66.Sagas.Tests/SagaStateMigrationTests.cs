using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaStateMigrationTests
{
    [Theory]
    [InlineAutoData("success")]
    [InlineAutoData("conflict")]
    [InlineAutoData("callback")]
    [InlineAutoData("conversion")]
    [InlineAutoData("exception")]
    [InlineAutoData("future")]
    public void StateAndSchemaAdvanceOnlyInTheWinningStep(string mode, Guid id)
    {
        var scenario = new Scenario(id, mode);
        this.Given(_ => scenario.GivenAStoredWorkflow())
            .When(_ => scenario.WhenTheCurrentHandlerRuns())
            .Then(_ => scenario.ThenOnlyTheWinningVersionWasSaved())
            .BDDfy();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void TheUpgradePathCannotSkipOrRepeatAVersion(int fromVersion)
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentOutOfRangeException>(() => services.AddRoute66(routes => routes.UseSagas(options =>
        {
            options.UseInMemoryStore();
            options.Add<Workflow, State>().StartsWith<Opened>(m => m.Id)
                .MigrateState(1, state => state)
                .MigrateState(fromVersion, state => state);
        })));
    }

    private sealed record Opened(Guid Id) : IEvent;
    private sealed record Paid(Guid Id) : IEvent;
    private sealed class State
    {
        public int Count { get; set; }
    }

    private sealed class Workflow(Scenario scenario) : IStartSagaHandler<State, Opened>, IContinueSagaHandler<State, Paid>
    {
        public Task HandleAsync(ISagaContext<State, Opened> context, CancellationToken token) => Task.CompletedTask;

        public async Task HandleAsync(ISagaContext<State, Paid> context, CancellationToken token)
        {
            await scenario.OnStepAsync(context.State.Count, token);
            context.State.Count++;
        }
    }

    private sealed class Scenario(Guid id, string mode)
    {
        private readonly InMemorySagaStateStore _store = new();
        private readonly List<int> _observedCounts = new();
        private StoredSagaState _initial = null!;
        private Exception? _error;
        private string Key => id.ToString();

        public async Task GivenAStoredWorkflow()
        {
            var history = mode == "future"
                ? """{"StateVersion":77,"Owner":"urn:shop","InstanceId":"order","MessageIds":["placed"]}"""
                : """{"Owner":"urn:shop","InstanceId":"order","MessageIds":["placed"]}""";
            await _store.InsertAsync("orders", Key, new SagaRecord("""{"OldCount":2}""", null, history));
            _initial = (await _store.FindAsync("orders", Key)).ShouldNotBeNull();
        }

        public async Task WhenTheCurrentHandlerRuns()
        {
            var services = new ServiceCollection();
            services.AddSingleton(this);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:shop");
                routes.UseDirect(direct => direct.Publish<Paid>());
                routes.UseSagas(options =>
                {
                    options.UseStore(_store);
                    options.Add<Workflow, State>().Named("orders")
                        .StartsWith<Opened>(m => m.Id.ToString()).ContinuesWith<Paid>(m => m.Id.ToString())
                        .MigrateState(1, old => JsonSerializer.SerializeToElement(new { Items = old.GetProperty("OldCount").GetInt32() }))
                        .MigrateState(2, previous => mode switch
                        {
                            "conversion" => default,
                            "exception" => throw new FormatException("private state"),
                            _ => JsonSerializer.SerializeToElement(new State { Count = previous.GetProperty("Items").GetInt32() })
                        });
                });
            });
            await using var provider = services.BuildServiceProvider(validateScopes: true);
            var router = provider.GetRequiredService<IEventRouter>();
            _error = await Record.ExceptionAsync(() => router.PublishAsync(new Paid(id)));
        }

        public async Task OnStepAsync(int count, CancellationToken token)
        {
            _observedCounts.Add(count);
            if (mode == "callback") throw new IOException();
            if (mode == "conflict" && _observedCounts.Count == 1)
            {
                var winner = new SagaRecord("""{"OldCount":8}""", null, _initial.HandledMessageIds);
                await _store.UpdateAsync("orders", Key, winner, _initial.Version, token);
            }
        }

        public async Task ThenOnlyTheWinningVersionWasSaved()
        {
            var stored = (await _store.FindAsync("orders", Key)).ShouldNotBeNull();
            if (mode is "success" or "conflict")
            {
                _error.ShouldBeNull();
                _observedCounts.ShouldBe(mode == "conflict" ? new[] { 2, 8 } : new[] { 2 });
                SagaHistory.Read(stored).StateVersion.ShouldBe(3);
                JsonSerializer.Deserialize<State>(stored.State!)!.Count.ShouldBe(mode == "conflict" ? 9 : 3);
                return;
            }

            if (mode == "callback") _error.ShouldBeOfType<IOException>();
            else if (mode is "conversion" or "exception") _error.ShouldBeOfType<JsonException>().ToString().ShouldNotContain("private state");
            else _error.ShouldBeOfType<InvalidOperationException>();
            _observedCounts.Count.ShouldBe(mode == "callback" ? 1 : 0);
            stored.ShouldBeEquivalentTo(_initial);
        }
    }
}
