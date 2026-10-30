using System.Text.Json.Nodes;
using FluentAssertions;

namespace Late4dTrain.Route66.Sagas.Tests.Fixtures;

// Drives a store through the contract every saga store must keep. Each store's fixture only says how to create it.
public abstract class SagaStateStoreContractFixture
{
    private const string SagaName = "Late4dTrain.Checkout";

    private readonly string _sagaKey = Guid.NewGuid().ToString();
    private ISagaStateStore? _store;
    private StoredSagaState? _loaded;
    private StoredSagaState? _found;
    private Func<Task>? _action;

    protected abstract ISagaStateStore CreateStore();

    // Null when the store can be tested here; otherwise why not, e.g. which environment variable to set.
    protected virtual string? Unavailable => null;

    public void SkipUnlessTheStoreIsAvailable()
    {
        Skip.If(Unavailable is not null, Unavailable);
    }

    public void GivenAnEmptyStore()
    {
        _store = CreateStore();
    }

    public void GivenTheSagaIsStoredWith(string state)
    {
        GivenAnEmptyStore();
        Store.InsertAsync(SagaName, _sagaKey, state).GetAwaiter().GetResult();
        _loaded = Store.FindAsync(SagaName, _sagaKey).GetAwaiter().GetResult();
    }

    public void WhenFindingTheSaga()
    {
        AndFindingTheSaga();
    }

    public void AndFindingTheSaga()
    {
        _found = Store.FindAsync(SagaName, _sagaKey).GetAwaiter().GetResult();
    }

    public void WhenFindingAnotherSagaWithTheSameKey()
    {
        _found = Store.FindAsync("Late4dTrain.Refund", _sagaKey).GetAwaiter().GetResult();
    }

    public void WhenInsertingTheSagaWith(string state)
    {
        Store.InsertAsync(SagaName, _sagaKey, state).GetAwaiter().GetResult();
    }

    public void WhenInsertingTheSagaAgainWith(string state)
    {
        var store = Store;
        _action = () => store.InsertAsync(SagaName, _sagaKey, state);
    }

    public void WhenUpdatingTheLoadedSagaTo(string state)
    {
        Store.UpdateAsync(SagaName, _sagaKey, state, _loaded!.Version).GetAwaiter().GetResult();
    }

    public void WhenAnotherMessageUpdatesItFirstTo(string state)
    {
        var current = Store.FindAsync(SagaName, _sagaKey).GetAwaiter().GetResult()!;
        Store.UpdateAsync(SagaName, _sagaKey, state, current.Version).GetAwaiter().GetResult();
    }

    public void WhenAnotherMessageDeletesItFirst()
    {
        var current = Store.FindAsync(SagaName, _sagaKey).GetAwaiter().GetResult()!;
        Store.DeleteAsync(SagaName, _sagaKey, current.Version).GetAwaiter().GetResult();
    }

    public void AndUpdatingTheSagaLoadedEarlierTo(string state)
    {
        var store = Store;
        var loaded = _loaded!;
        _action = () => store.UpdateAsync(SagaName, _sagaKey, state, loaded.Version);
    }

    public void WhenDeletingTheLoadedSaga()
    {
        Store.DeleteAsync(SagaName, _sagaKey, _loaded!.Version).GetAwaiter().GetResult();
    }

    public void AndDeletingTheSagaLoadedEarlier()
    {
        var store = Store;
        var loaded = _loaded!;
        _action = () => store.DeleteAsync(SagaName, _sagaKey, loaded.Version);
    }

    public void ThenNothingShouldBeFound()
    {
        _found.Should().BeNull();
    }

    public void ThenTheStoredStateShouldBe(string state)
    {
        _found.Should().NotBeNull();

        ShouldBeTheSameJson(_found!.State, state);
        _found.Version.Should().NotBeNullOrEmpty();
    }

    public void ThenTheStoredStateShouldStillBe(string state)
    {
        ShouldBeTheSameJson(Store.FindAsync(SagaName, _sagaKey).GetAwaiter().GetResult()!.State, state);
    }

    public void ThenTheVersionShouldHaveChanged()
    {
        Store.FindAsync(SagaName, _sagaKey).GetAwaiter().GetResult()!.Version.Should().NotBe(_loaded!.Version);
    }

    public void ThenItShouldFailWithAConflict()
    {
        _action.Should().NotBeNull();

        _action!.Should().ThrowAsync<SagaConflictException>()
            .Where(exception => exception.SagaName == SagaName && exception.SagaKey == _sagaKey)
            .GetAwaiter()
            .GetResult();
    }

    private ISagaStateStore Store => _store!;

    // A store may reformat the JSON (PostgreSQL's jsonb does), as long as the values come back the same.
    private static void ShouldBeTheSameJson(string actual, string expected)
    {
        JsonNode.DeepEquals(JsonNode.Parse(actual), JsonNode.Parse(expected)).Should().BeTrue($"\"{actual}\" should hold the same JSON as \"{expected}\"");
    }
}

public class InMemorySagaStateStoreFixture : SagaStateStoreContractFixture
{
    protected override ISagaStateStore CreateStore()
    {
        return new InMemorySagaStateStore();
    }
}
