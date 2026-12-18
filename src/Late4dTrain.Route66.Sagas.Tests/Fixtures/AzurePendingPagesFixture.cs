using Azure.Data.Tables;
using Late4dTrain.Route66.Sagas.AzureTableStorage;
using Shouldly;

namespace Late4dTrain.Route66.Sagas.Tests.Fixtures;

public sealed class AzurePendingPagesFixture : IAsyncDisposable
{
    private const string Saga = "checkout";
    private const int Count = 1002;
    private static readonly string Receipt = new('A', 64);
    private TableClient? _table;
    private ISagaPendingDeliveryQuery _lookup = null!;
    private IReadOnlyList<string> _keys = [];

    public void SkipUnlessTheStoreIsAvailable()
    {
        var reason = DurableStores.Unavailable(DurableStores.AzureTablesVariable, "Azure Table Storage");
        Skip.If(reason is not null, reason);
    }

    private async Task<TableClient> CreateTableAsync()
    {
        var name = DurableStores.FreshName("Pending");
        var connection = DurableStores.ConnectionString(DurableStores.AzureTablesVariable)!;
        var table = new TableClient(connection, name);
        await table.CreateAsync();
        _table = table;
        _lookup = new AzureTableSagaStateStore(new AzureTableSagaStoreOptions { ConnectionString = connection, TableName = name });
        return table;
    }

    public async Task GivenAnEscapedAliasBeforeAValidPendingRow()
    {
        var table = await CreateTableAsync();
        // The raw alias decodes to "A". Seeking after that logical key would skip "0".
        await table.AddEntityAsync(new TableEntity(Saga, "%41") { ["HasUnsentMessages"] = true });
        await ((ISagaStateStore)_lookup).InsertAsync(Saga, "0", new SagaRecord(null, "[]", null));
    }

    public async Task WhenReadingOnePhysicalRowAtATime()
    {
        var query = (ISagaPageQuery)_lookup;
        var keys = new List<string>();
        string? continuation = null;
        for (var i = 0; i < 4; i++)
        {
            var page = await query.ReadPageAsync(Saga, SagaPageKind.Pending, DateTimeOffset.MaxValue,
                keys.LastOrDefault(), continuation, 1);
            keys.AddRange(page.Items.Select(item => item.Key));
            if (!page.HasMore)
            {
                _keys = keys;
                return;
            }
            continuation = page.Continuation;
        }
        throw new InvalidOperationException("The physical page did not advance.");
    }

    public void ThenOnlyTheCanonicalRowIsReachable() => _keys.ShouldBe(["0"]);

    public async Task GivenMoreThanOnePageOfPendingRecords()
    {
        var table = await CreateTableAsync();

        // Seed in transactions to avoid over a thousand setup requests. The last page contains
        // both a terminal matching record and a terminal record missing its receipt.
        var current = $$"""[{"InputReceipt":"{{Receipt}}","Kind":"event"}]""";
        const string incomplete = """[{"Kind":"event"}]""";
        foreach (var batch in Enumerable.Range(0, Count).Chunk(100))
        {
            await table.SubmitTransactionAsync(batch.Select(index => new TableTransactionAction(
                TableTransactionActionType.Add, new TableEntity(Saga, Key(index))
                {
                    ["HasUnsentMessages"] = true,
                    ["UnsentMessages"] = index == Count - 1 ? incomplete : current
                })));
        }
    }

    public async Task WhenLookingForPendingKeysByReceipt() =>
        _keys = await _lookup.FindPendingKeysAsync(Saga, Receipt);

    public void ThenOnlyMatchingKeysAreReturnedOnce() =>
        _keys.ShouldBe(Enumerable.Range(0, Count - 1).Select(Key), ignoreOrder: true);

    public async ValueTask DisposeAsync()
    {
        if (_table is not null)
        {
            await _table.DeleteAsync();
        }
    }

    private static string Key(int index) => index.ToString("D5", System.Globalization.CultureInfo.InvariantCulture);
}
