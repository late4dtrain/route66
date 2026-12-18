using System.Text.Json;
using System.Text.Json.Nodes;
using PendingBatch = Late4dTrain.Route66.Sagas.UnsentMessages;
using Shouldly;

namespace Late4dTrain.Route66.Sagas.Tests.Fixtures;

// Drives a store through the contract every saga store must keep. Each store's fixture only says how to create it.
public abstract class SagaStateStoreContractFixture
{
    private const string SagaName = "Late4dTrain.Checkout";
    private const string UnsentMessages = $$"""[{"InputReceipt":"{{ReceiptId}}","Kind":"event","MessageId":"m-1"}]""";
    private const string HandledMessageIds = """{"InstanceId":"checkout","Owner":"urn:shop","MessageIds":["m-0","m-1"]}""";
    private const string ReceiptId = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
    private const string TerminalKey = "checkout/#?%";

    private readonly string _sagaKey = Guid.NewGuid().ToString();
    private readonly string _otherSagaKey = Guid.NewGuid().ToString();
    private readonly string _checkout = $"Shop's/Checkout/{Guid.NewGuid():N}";
    private readonly string _refund = $"Shop's/Refund/{Guid.NewGuid():N}";
    private readonly string _longestName = ("Late4dTrain." + Guid.NewGuid().ToString("N")).PadRight(200, 'n');
    private readonly string _longestKey = Guid.NewGuid().ToString("N").PadRight(250, 'k');
    private ISagaStateStore? _store;
    private StoredSagaState? _loaded;
    private StoredSagaState? _found;
    private string? _returnedVersion;
    private IReadOnlyList<SagaIdentity> _withUnsentMessages = Array.Empty<SagaIdentity>();
    private IReadOnlyList<string> _pendingKeys = Array.Empty<string>();
    private Func<Task>? _action;

    protected abstract ISagaStateStore CreateStore();

    internal SagaContractTests.Scenario ReplayScenario(Guid id) => new(id, CreateStore());

    internal SagaDeadlineRecoveryTests.Scenario DeadlineScenario(Guid id) => new(id, CreateStore());

    private static readonly DateTimeOffset Cutoff = DateTimeOffset.UnixEpoch.AddDays(15).AddTicks(1);
    private ISagaMaintenanceQuery Maintenance => (ISagaMaintenanceQuery)Store;
    private ISagaPageQuery Pages => (ISagaPageQuery)Store;
    private readonly List<string> _visited = new();

    public async Task AndPendingRecordsAcrossNames()
    {
        var pending = new SagaRecord("{}", UnsentMessages, HandledMessageIds);
        foreach (var key in new[] { "a", "A", "a ", "/#?%", "%2F#?%", "é", "e\u0301" })
            await Store.InsertAsync(_checkout, key, pending);
        await Store.InsertAsync(_refund, "foreign", pending);
        await Store.InsertAsync(_checkout, "idle", new SagaRecord("{}", null, HandledMessageIds));
    }

    public async Task WhenPagingAndReplacingCandidates()
    {
        (await Pages.ReadPageAsync(_checkout, SagaPageKind.Pending, Cutoff, null, null, 2)).Items.ShouldBeEmpty();
        string? after = null;
        string? continuation = null;
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(5);
        for (var pageNumber = 0; pageNumber < 20; pageNumber++)
        {
            var page = await Pages.ReadPageAsync(_checkout, SagaPageKind.Pending, cutoff, after, continuation, 2);
            page.Items.Count.ShouldBeLessThanOrEqualTo(2);
            foreach (var candidate in page.Items)
            {
                var row = (await Store.FindAsync(_checkout, candidate.Key)).ShouldNotBeNull();
                row.Version.ShouldBe(candidate.Version);
                after = candidate.Key;
                _visited.Add(candidate.Key);
            }
            if (_visited.Count == 2 && page.Items.Count > 0)
            {
                var last = page.Items[^1];
                await Store.DeleteAsync(_checkout, last.Key, last.Version);
                await Store.InsertAsync(_checkout, last.Key, new SagaRecord("{}", UnsentMessages, HandledMessageIds));
                (await Store.FindAsync(_checkout, last.Key)).ShouldNotBeNull().Version.ShouldNotBe(last.Version);
            }
            if (!page.HasMore) return;
            continuation = page.Continuation;
        }
        throw new InvalidOperationException("The provider cursor never reached the end.");
    }

    public void ThenOnlyTheExpectedRowsWereVisited() =>
        _visited.ShouldBe(new[] { "sending", "a", "A", "a ", "/#?%", "%2F#?%", "é", "e\u0301" }, ignoreOrder: true);

    public async Task AndTimerInspectionIncludesBusyKeysButMaintenanceDoesNot()
    {
        var timers = await Pages.ReadPageAsync(_checkout, SagaPageKind.Timers, Cutoff, null, null, 20);
        timers.Items.Select(row => row.Key).ShouldBe(_visited.Concat([TerminalKey, "checkout/%", "later"]), ignoreOrder: true);
        var due = await Pages.ReadPageAsync(_checkout, SagaPageKind.Maintenance, Cutoff, null, null, 20);
        due.Items.Select(row => row.Key).ShouldBe(new[] { TerminalKey, "checkout/%" }, ignoreOrder: true);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            Pages.ReadPageAsync(_checkout, SagaPageKind.Pending, Cutoff, null, null, 2, new CancellationToken(true)));
    }

    public async Task GivenDeadlineRecordsAndAnUnrelatedOwner()
    {
        GivenAnEmptyStore();
        var due = new SagaRecord("{}", null, HandledMessageIds, Cutoff);
        await Store.InsertAsync(_checkout, TerminalKey, due);
        await Store.InsertAsync(_checkout, "checkout/%", due);
        await Store.InsertAsync(_checkout.ToUpperInvariant(), "foreign", due);
        await Store.InsertAsync(_checkout, "later", new SagaRecord("{}", null, HandledMessageIds, Cutoff.AddTicks(1)));
        await Store.InsertAsync(_checkout, "sending", new SagaRecord(null, UnsentMessages, HandledMessageIds));
    }

    public async Task WhenPagingDueRecords()
    {
        var first = (await Maintenance.FindMaintenanceKeysAsync(_checkout, Cutoff, null, 1)).ShouldHaveSingleItem();
        var next = (await Maintenance.FindMaintenanceKeysAsync(_checkout, Cutoff, first, 1)).ShouldHaveSingleItem();
        _pendingKeys = new[] { first, next };
        (await Maintenance.FindMaintenanceKeysAsync(_checkout, Cutoff, next, 1)).ShouldBeEmpty();
    }

    public async Task ThenOnlyDueRecordsAreFoundOnce()
    {
        _pendingKeys.ShouldBe(new[] { TerminalKey, "checkout/%" }, ignoreOrder: true);
        (await Maintenance.FindMaintenanceKeysAsync(_checkout, null, null, 5)).ShouldBe(new[] { "sending" });
    }

    public async Task AndAConditionalUpdateRemovesTheDeadline()
    {
        var saved = (await Store.FindAsync(_checkout, TerminalKey)).ShouldNotBeNull();
        saved.MaintenanceAt.ShouldBe(Cutoff);
        await Store.UpdateAsync(_checkout, TerminalKey, new SagaRecord(saved.State, null, saved.HandledMessageIds), saved.Version);
        await Assert.ThrowsAsync<SagaConflictException>(() => Store.UpdateAsync(_checkout, TerminalKey, saved, saved.Version));
        (await Store.FindAsync(_checkout, TerminalKey)).ShouldNotBeNull().MaintenanceAt.ShouldBeNull();
        (await Maintenance.FindMaintenanceKeysAsync(_checkout, Cutoff, null, 5)).ShouldBe(new[] { "checkout/%" });
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            Maintenance.FindMaintenanceKeysAsync(_checkout, Cutoff, null, 10, cancelled.Token));
    }

    public async Task WhenTheDeadlineDoesNotFitTheHistoryProperty()
    {
        GivenAnEmptyStore();
        _loaded = new StoredSagaState("{}", null, HandledMessageIds,
            await Store.InsertAsync(_checkout, TerminalKey, new SagaRecord("{}", null, HandledMessageIds)));
        var tooLong = JsonSerializer.Serialize(new { Due = new string('x', 32 * 1024) });
        _action = () => Store.UpdateAsync(_checkout, TerminalKey, new SagaRecord("{}", null, tooLong, Cutoff), _loaded.Version);
    }

    public async Task ThenTheOversizedHistoryDoesNotReplaceTheRecord()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(_action!);
        error.Message.ShouldContain("handled message IDs", Case.Sensitive);
        (await Store.FindAsync(_checkout, TerminalKey)).ShouldBeEquivalentTo(_loaded);
        (await Maintenance.FindMaintenanceKeysAsync(_checkout, Cutoff, null, 1)).ShouldBeEmpty();
    }

    private readonly List<(string Name, string Key, string Version)> _pairs = new();

    public async Task GivenExactNamesAndKeys(string first, string second)
    {
        _store = CreateStore();
        var name = _checkout.PadRight(200 - Math.Max(first.Length, second.Length), 'n');
        var key = _sagaKey.PadRight(250 - Math.Max(first.Length, second.Length), 'k');
        var pending = new SagaRecord("{}", UnsentMessages, HandledMessageIds);
        foreach (var pair in new[] { (name + first, key + first), (name + first, key + second), (name + second, key + first) })
        {
            var version = await Store.InsertAsync(pair.Item1, pair.Item2, pending);
            _pairs.Add((pair.Item1, pair.Item2, version));
        }
    }

    public async Task WhenLookingForOneExactName()
    {
        var name = _pairs[0].Name;
        _pendingKeys = await ((ISagaPendingDeliveryQuery)Store).FindPendingKeysAsync(name, ReceiptId, CancellationToken.None);
        _withUnsentMessages = await ((ISagaOutboxQuery)Store).FindWithUnsentMessagesAsync(
            new[] { name }, DateTimeOffset.UtcNow.AddMinutes(1), 3);
    }

    public void ThenTheScanAndReceiptLookupFindBothExactKeys()
    {
        var expected = new[] { _pairs[0].Key, _pairs[1].Key };
        _pendingKeys.ShouldBe(expected, ignoreOrder: true);
        _withUnsentMessages.Select(s => s.SagaKey).ShouldBe(expected, ignoreOrder: true);
        _withUnsentMessages.All(s => s.SagaName == _pairs[0].Name).ShouldBeTrue();
    }

    public async Task AndEachVersionCanOnlyUpdateAndDeleteItsOwnRecord()
    {
        foreach (var (name, key, version) in _pairs)
        {
            (await Store.FindAsync(name, key)).ShouldNotBeNull().Version.ShouldBe(version);
            var changed = await Store.UpdateAsync(name, key, new SagaRecord("{}", null, null), version);
            await Assert.ThrowsAsync<SagaConflictException>(() => Store.DeleteAsync(name, key, version));
            await Store.DeleteAsync(name, key, changed);
            (await Store.FindAsync(name, key)).ShouldBeNull();
        }
    }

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
        Store.InsertAsync(SagaName, _sagaKey, new SagaRecord(state, null, null)).GetAwaiter().GetResult();
        _loaded = Find(_sagaKey);
    }

    public void GivenOneSagaWithUnsentMessagesAndOneWithout()
    {
        GivenAnEmptyStore();
        Store.InsertAsync(SagaName, _sagaKey, new SagaRecord("""{"Step":1}""", UnsentMessages, HandledMessageIds)).GetAwaiter().GetResult();
        Store.InsertAsync(SagaName, _otherSagaKey, new SagaRecord("""{"Step":1}""", null, HandledMessageIds)).GetAwaiter().GetResult();
    }

    public void GivenOtherSagasHaveEnoughPendingMessagesToFillThePage()
    {
        GivenAnEmptyStore();
        var pending = new SagaRecord(null, UnsentMessages, null);
        // Earlier by insertion time and partition key. Case alone must also distinguish owners.
        var foreignName = _checkout.ToUpperInvariant();
        for (var i = 0; i < 3; i++)
        {
            Store.InsertAsync(foreignName, $"foreign-{i}", pending).GetAwaiter().GetResult();
        }

        Store.InsertAsync(_checkout, _otherSagaKey, new SagaRecord("{}", null, HandledMessageIds)).GetAwaiter().GetResult();
        Store.InsertAsync(_checkout, _sagaKey, pending).GetAwaiter().GetResult();
        Store.InsertAsync(_refund, _otherSagaKey, new SagaRecord("{}", UnsentMessages, HandledMessageIds)).GetAwaiter().GetResult();
    }

    public void GivenPendingDeliveriesWithMatchingDifferentAndMissingReceipts()
    {
        GivenAnEmptyStore();
        // Exercise the same serialized layout used by the runner and the text-store filters.
        var body = JsonSerializer.SerializeToElement(new { OrderId = "order-1" });
        var matching = new UnsentMessage { InputReceipt = ReceiptId, Kind = "event", MessageId = "m-1", Message = body };
        var other = new UnsentMessage { InputReceipt = ReceiptId.ToLowerInvariant(), Kind = "command", MessageId = "m-2", Message = body };
        var terminal = new SagaRecord(null, PendingBatch.Append(null, [matching]), null);
        Store.InsertAsync(_checkout, TerminalKey, terminal).GetAwaiter().GetResult();
        Store.InsertAsync(_checkout, _sagaKey, new SagaRecord("{}", PendingBatch.Append(null, [matching, other]), HandledMessageIds)).GetAwaiter().GetResult();
        Store.InsertAsync(_checkout, "different", new SagaRecord("{}", PendingBatch.Append(null, [other]), HandledMessageIds)).GetAwaiter().GetResult();
        Store.InsertAsync(_checkout, "sent", new SagaRecord("{}", null, HandledMessageIds)).GetAwaiter().GetResult();
        Store.InsertAsync(_checkout.ToUpperInvariant(), "case", terminal).GetAwaiter().GetResult();
        Store.InsertAsync(_checkout + " ", "space", terminal).GetAwaiter().GetResult();

        // A property on the application message is not a receipt on the envelope.
        var bodyOnly = JsonSerializer.Serialize(new[] { new { Kind = "event", Message = new { InputReceipt = ReceiptId } } });
        Store.InsertAsync(_checkout, "body-only", new SagaRecord(null, bodyOnly, HandledMessageIds)).GetAwaiter().GetResult();
        Store.InsertAsync(_checkout, "null", new SagaRecord(null, """[{"InputReceipt":null}]""", HandledMessageIds)).GetAwaiter().GetResult();
    }

    public async Task GivenEquivalentReceiptEncodings()
    {
        GivenAnEmptyStore();
        // The same digest with a JSON escape inside its first string. A text search cannot find it.
        var escaped = ReceiptId.Replace("ABC", @"A\u0042C", StringComparison.Ordinal);
        var pending = $$"""[{"InputReceipt":"{{escaped}}","Kind":"command"}]""";
        var reordered = $$"""[{"Kind":"event","InputReceipt":"{{ReceiptId}}"}]""";
        await Store.InsertAsync(_checkout, "escaped", new SagaRecord(null, pending, HandledMessageIds));
        await Store.InsertAsync(_checkout, "reordered", new SagaRecord("{}", reordered, HandledMessageIds));
    }

    public async Task GivenTheReceiptOnlyOccursInTheBodyOrTail()
    {
        GivenAnEmptyStore();
        var other = ReceiptId.ToLowerInvariant();
        var body = JsonSerializer.Serialize(new[] { new { InputReceipt = other, Message = new { InputReceipt = ReceiptId } } });
        var tail = $$"""[{"InputReceipt":"{{other}}"},{"InputReceipt":"{{ReceiptId}}"}]""";
        await Store.InsertAsync(_checkout, "body", new SagaRecord("{}", body, HandledMessageIds));
        await Store.InsertAsync(_checkout, "tail", new SagaRecord(null, tail, HandledMessageIds));
    }

    public async Task AndAnUnpairedSurrogateInAnotherReceipt()
    {
        var invalid = $$"""[{"InputReceipt":"\uD800{{ReceiptId[1..]}}"}]""";
        await Store.InsertAsync(_checkout, "corrupt", new SagaRecord(null, invalid, null));
    }

    public void WhenFindingTheSaga()
    {
        AndFindingTheSaga();
    }

    public void AndFindingTheSaga()
    {
        _found = Find(_sagaKey);
    }

    public void WhenFindingAnotherSagaWithTheSameKey()
    {
        _found = Store.FindAsync("Late4dTrain.Refund", _sagaKey).GetAwaiter().GetResult();
    }

    public void WhenInsertingTheSagaWith(string state)
    {
        _returnedVersion = Store.InsertAsync(SagaName, _sagaKey, new SagaRecord(state, null, null)).GetAwaiter().GetResult();
    }

    public void WhenWritingWithAnInvalidVersion(bool delete, string version)
    {
        var store = Store;
        _action = delete
            ? () => store.DeleteAsync(SagaName, _sagaKey, version)
            : () => store.UpdateAsync(SagaName, _sagaKey, new SagaRecord("""{"Step":2}""", null, null), version);
    }

    public void WhenUpdatingTheLoadedSagaWithAllThreeParts()
    {
        Store.UpdateAsync(SagaName, _sagaKey, new SagaRecord("""{"Step":2}""", UnsentMessages, HandledMessageIds), _loaded!.Version).GetAwaiter().GetResult();
    }

    public void WhenInsertingAFinishedSagaWithUnsentMessages()
    {
        _returnedVersion = Store.InsertAsync(SagaName, _sagaKey, new SagaRecord(null, UnsentMessages, null)).GetAwaiter().GetResult();
    }

    // The longest the stores have to hold: SQL Server's columns are 200 and 250 characters, the narrowest of them.
    public void WhenInsertingASagaWithTheLongestNameAndKeyEveryStoreHolds()
    {
        _returnedVersion = Store.InsertAsync(_longestName, _longestKey, new SagaRecord("""{"Step":1}""", null, null)).GetAwaiter().GetResult();
    }

    public void WhenInsertingTheSagaAgainWith(string state)
    {
        var store = Store;
        _action = () => store.InsertAsync(SagaName, _sagaKey, new SagaRecord(state, null, null));
    }

    public void WhenUpdatingTheLoadedSagaTo(string state)
    {
        _returnedVersion = Store.UpdateAsync(SagaName, _sagaKey, new SagaRecord(state, null, null), _loaded!.Version).GetAwaiter().GetResult();
    }

    public void AndUpdatingItWithTheReturnedVersion(string state)
    {
        _returnedVersion = Store.UpdateAsync(SagaName, _sagaKey, new SagaRecord(state, null, null), _returnedVersion!).GetAwaiter().GetResult();
    }

    public void WhenAnotherMessageUpdatesItFirstTo(string state)
    {
        var current = Find(_sagaKey)!;
        Store.UpdateAsync(SagaName, _sagaKey, new SagaRecord(state, null, null), current.Version).GetAwaiter().GetResult();
    }

    public void WhenAnotherMessageDeletesItFirst()
    {
        var current = Find(_sagaKey)!;
        Store.DeleteAsync(SagaName, _sagaKey, current.Version).GetAwaiter().GetResult();
    }

    public void WhenAnotherMessageReplacesTheSagaWith(string state)
    {
        WhenAnotherMessageDeletesItFirst();
        WhenInsertingTheSagaWith(state);
    }

    public void AndTheSagaIsUpdatedAndReloadedWith(string state)
    {
        WhenUpdatingTheLoadedSagaTo(state);
        _loaded = Find(_sagaKey);
    }

    public void AndUpdatingTheSagaLoadedEarlierTo(string state)
    {
        var store = Store;
        var loaded = _loaded!;
        _action = () => store.UpdateAsync(SagaName, _sagaKey, new SagaRecord(state, null, null), loaded.Version);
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

    // Stores keep their own clocks, so the cut-off is set well away from now in either direction.
    public void WhenLookingForUnsentMessagesChangedBeforeAMinuteFromNow()
    {
        _withUnsentMessages = Store.FindWithUnsentMessagesAsync(DateTimeOffset.UtcNow.AddMinutes(1), 1000).GetAwaiter().GetResult();
    }

    public void WhenLookingForUnsentMessagesChangedBeforeAnHourAgo()
    {
        _withUnsentMessages = Store.FindWithUnsentMessagesAsync(DateTimeOffset.UtcNow.AddHours(-1), 1000).GetAwaiter().GetResult();
    }

    public void WhenLookingForPendingCheckoutsAndRefunds(int maxCount)
    {
        _withUnsentMessages = ((ISagaOutboxQuery)Store).FindWithUnsentMessagesAsync(
            new[] { _checkout, _refund }, DateTimeOffset.UtcNow.AddMinutes(1), maxCount).GetAwaiter().GetResult();
    }

    public void WhenLookingForPendingMessagesWithManyRegisteredNames()
    {
        var names = Enumerable.Range(0, 2100).Select(i => $"Unused-{i}").Append(_checkout).Append(_refund).ToArray();
        _withUnsentMessages = ((ISagaOutboxQuery)Store).FindWithUnsentMessagesAsync(
            names, DateTimeOffset.UtcNow.AddMinutes(1), 2).GetAwaiter().GetResult();
    }

    public void WhenLookingForPendingMessagesWithNoRegisteredNames()
    {
        _withUnsentMessages = ((ISagaOutboxQuery)Store).FindWithUnsentMessagesAsync(
            Array.Empty<string>(), DateTimeOffset.UtcNow.AddMinutes(1), 2).GetAwaiter().GetResult();
    }

    public void WhenLookingForPendingKeysByReceipt()
    {
        _pendingKeys = ((ISagaPendingDeliveryQuery)Store).FindPendingKeysAsync(
            _checkout, ReceiptId, CancellationToken.None).GetAwaiter().GetResult();
    }

    public void WhenLookingForPendingKeysWithACancelledToken()
    {
        _action = () => ((ISagaPendingDeliveryQuery)Store).FindPendingKeysAsync(
            _checkout, ReceiptId, new CancellationToken(canceled: true));
    }

    public void ThenNothingShouldBeFound()
    {
        _found.ShouldBeNull();
    }

    public void ThenTheStoredStateShouldBe(string state)
    {
        _found.ShouldNotBeNull();

        ShouldBeTheSameJson(_found!.State, state);
        _found.UnsentMessages.ShouldBeNull();
        _found.Version.ShouldNotBeNullOrEmpty();
    }

    public void ThenItShouldBeFoundByThatNameAndKey()
    {
        var found = Store.FindAsync(_longestName, _longestKey).GetAwaiter().GetResult();

        found.ShouldNotBeNull();
        ShouldBeTheSameJson(found!.State, """{"Step":1}""");
        found.Version.ShouldBe(_returnedVersion);
    }

    public void ThenTheStoredStateShouldStillBe(string state)
    {
        ShouldBeTheSameJson(Find(_sagaKey)!.State, state);
    }

    public void ThenTheVersionShouldHaveChanged()
    {
        Find(_sagaKey)!.Version.ShouldNotBe(_loaded!.Version);
    }

    public void ThenTheReturnedVersionShouldBeTheStoredOne()
    {
        _returnedVersion.ShouldNotBeNullOrEmpty();
        Find(_sagaKey)!.Version.ShouldBe(_returnedVersion);
    }

    public void ThenTheStoredRecordShouldHaveNoStateAndTheUnsentMessages()
    {
        var found = Find(_sagaKey);

        found.ShouldNotBeNull();
        found!.State.ShouldBeNull();
        ShouldBeTheSameJson(found.UnsentMessages, UnsentMessages);
    }

    public void ThenAllThreePartsShouldReadBack()
    {
        var found = Find(_sagaKey);

        found.ShouldNotBeNull();
        ShouldBeTheSameJson(found!.State, """{"Step":2}""");
        ShouldBeTheSameJson(found.UnsentMessages, UnsentMessages);
        ShouldBeTheSameJson(found.HandledMessageIds, HandledMessageIds);
    }

    public void ThenOnlyTheSagaWithUnsentMessagesShouldBeFound()
    {
        _withUnsentMessages.ShouldContain(saga => saga.SagaName == SagaName && saga.SagaKey == _sagaKey);
        _withUnsentMessages.ShouldNotContain(saga => saga.SagaKey == _otherSagaKey);
    }

    public void ThenNeitherSagaShouldBeFound()
    {
        _withUnsentMessages.ShouldNotContain(saga => saga.SagaKey == _sagaKey || saga.SagaKey == _otherSagaKey);
    }

    public void ThenOnlyThePendingCheckoutAndRefundShouldBeFound()
    {
        _withUnsentMessages.Count().ShouldBe(2);
        _withUnsentMessages.ShouldContain(saga => saga.SagaName == _checkout && saga.SagaKey == _sagaKey);
        _withUnsentMessages.ShouldContain(saga => saga.SagaName == _refund && saga.SagaKey == _otherSagaKey);
    }

    public void ThenOnePendingCheckoutOrRefundShouldBeFound()
    {
        var saga = _withUnsentMessages.ShouldHaveSingleItem();
        saga.SagaName.ShouldBeOneOf(_checkout, _refund);
    }

    public void ThenNoPendingMessagesShouldBeFound()
    {
        _withUnsentMessages.ShouldBeEmpty();
    }

    public void ThenOnlyTheMatchingKeysShouldBeFound()
    {
        _pendingKeys.ShouldBe(new[] { TerminalKey, _sagaKey }, ignoreOrder: true);
    }

    public void ThenBothEncodingsShouldBeFound() =>
        _pendingKeys.ShouldBe(new[] { "escaped", "reordered" }, ignoreOrder: true);

    public void ThenNoCandidatesShouldNeedReloading() => _pendingKeys.ShouldBeEmpty();

    public void ThenTheLookupShouldBeCancelled()
    {
        _action!.ShouldThrowAsync<OperationCanceledException>().GetAwaiter().GetResult();
    }

    public void ThenItShouldFailWithAConflict()
    {
        _action.ShouldNotBeNull();

        var exception = _action!.ShouldThrowAsync<SagaConflictException>().GetAwaiter().GetResult();
        exception.SagaName.ShouldBe(SagaName);
        exception.SagaKey.ShouldBe(_sagaKey);
    }

    private ISagaStateStore Store => _store!;

    private StoredSagaState? Find(string sagaKey)
    {
        return Store.FindAsync(SagaName, sagaKey).GetAwaiter().GetResult();
    }

    // A store may reformat the JSON (PostgreSQL's jsonb does), as long as the values come back the same.
    private static void ShouldBeTheSameJson(string? actual, string expected)
    {
        actual.ShouldNotBeNull();
        JsonNode.DeepEquals(JsonNode.Parse(actual!), JsonNode.Parse(expected)).ShouldBeTrue($"\"{actual}\" should hold the same JSON as \"{expected}\"");
    }
}

public class InMemorySagaStateStoreFixture : SagaStateStoreContractFixture
{
    protected override ISagaStateStore CreateStore()
    {
        return new InMemorySagaStateStore();
    }
}
