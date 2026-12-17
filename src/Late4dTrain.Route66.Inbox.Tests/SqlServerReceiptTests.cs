using AutoFixture.Xunit2;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Inbox.Tests.Fixtures;
using Late4dTrain.Route66.Outbox.SqlServer;
using Microsoft.Data.SqlClient;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Inbox.Tests;

[Trait("Category", "Integration")]
public class SqlServerReceiptTests
{
    [SkippableTheory]
    [InlineAutoData(false, false, false)]
    [InlineAutoData(true, false, false)]
    [InlineAutoData(false, true, false)]
    [InlineAutoData(true, true, false)]
    [InlineAutoData(false, false, true)]
    [InlineAutoData(true, false, true)]
    [InlineAutoData(false, true, true)]
    [InlineAutoData(true, true, true)]
    public async Task ConcurrentOutboxInitializersCreateOnlyMissingIndexes(bool dropPending, bool dropCompleted, bool dropParked, Guid id)
    {
        const string variable = RelationalInboxFixture.SqlServer;
        var value = Environment.GetEnvironmentVariable(variable);
        Skip.If(string.IsNullOrWhiteSpace(value), $"Set {variable} to run this SQL Server integration test.");
        await using var fixture = new ExistingOutbox(value!, $"r66_]'{id:N}");
        this.Given(_ => fixture.GivenAnOutboxWithReceipts(dropPending, dropCompleted, dropParked))
            .When(_ => fixture.WhenInitializingConcurrentlyAndAgain())
            .Then(_ => fixture.ThenAllIndexesExistAndRetainedIndexesAreUnchanged())
            .And(_ => fixture.ThenThePendingBatchAndCompletedReceiptSurvive())
            .BDDfy();
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuotedTableAndSuppressedCountsPreserveReceiptSemantics(bool useOutbox)
    {
        const string variable = RelationalInboxFixture.SqlServer;
        var value = Environment.GetEnvironmentVariable(variable);
        Skip.If(string.IsNullOrWhiteSpace(value), $"Set {variable} to run this SQL Server integration test.");
        var name = $"r66_]'{Guid.NewGuid():N}";
        var table = $"[dbo].[{name.Replace("]", "]]")}]";
        await using var fixture = new RelationalReceiptFixture(() => new SqlConnection(value), table);

        SqlConnection OpenWithNoCount()
        {
            var connection = new SqlConnection(value);
            try
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "SET NOCOUNT ON";
                command.ExecuteNonQuery();
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        Action<Route66Builder> register = routes =>
        {
            if (useOutbox)
            {
                routes.UseOutbox(options => options.UseSqlServerStore(OpenWithNoCount, store => store.TableName = name));
            }
            else
            {
                routes.UseInbox(options => options.UseSqlServerStore(OpenWithNoCount, store => store.TableName = name));
            }
        };

        this.Given(_ => fixture.GivenTwoConcurrentInitializers(register))
            .When(_ => fixture.WhenOneAttemptRollsBackAndAnotherCommits())
            .Then(_ => fixture.ThenOnlyTheCommitSurvives())
            .And(_ => fixture.ThenOnlyTheCompletedReceiptCanExpire())
            .BDDfy();
    }

    private sealed class ExistingOutbox(string connection, string name) : IAsyncDisposable
    {
        private readonly string _table = $"[dbo].{Quote(name)}";
        private Dictionary<string, long> _retained = null!;

        private static string Quote(string identifier) => $"[{identifier.Replace("]", "]]")}]";

        private SqlServerOutboxStore CreateStore() => new(new SqlServerOutboxStoreOptions
        {
            ConnectionString = connection,
            TableName = name
        });

        public async Task GivenAnOutboxWithReceipts(bool dropPending, bool dropCompleted, bool dropParked)
        {
            var store = CreateStore();
            await store.InitializeAsync(default);
            await using (var pending = await store.BeginAsync("owner", "pending", default))
                await pending!.CommitAsync("batch", null, [], default);
            await using (var completed = await store.BeginAsync("owner", "completed", default))
                await completed!.CommitAsync(null, null, [], default);

            if (dropPending)
                await ExecuteAsync($"DROP INDEX {Quote(name + "_pending")} ON {_table}");
            if (dropCompleted)
                await ExecuteAsync($"DROP INDEX {Quote(name + "_completed")} ON {_table}");
            if (dropParked)
                await ExecuteAsync($"DROP INDEX {Quote(name + "_parked")} ON {_table}");
            _retained = await IndexPartitionsAsync();
        }

        public async Task WhenInitializingConcurrentlyAndAgain()
        {
            await Task.WhenAll(CreateStore().InitializeAsync(default), CreateStore().InitializeAsync(default));
            await CreateStore().InitializeAsync(default);
        }

        public async Task ThenAllIndexesExistAndRetainedIndexesAreUnchanged()
        {
            var indexes = await IndexPartitionsAsync();
            indexes.Keys.ShouldBe(new[] { name + "_completed", name + "_pending", name + "_parked" }, ignoreOrder: true);
            foreach (var (index, partition) in _retained)
                indexes[index].ShouldBe(partition);
        }

        public async Task ThenThePendingBatchAndCompletedReceiptSurvive()
        {
            var store = CreateStore();
            (await store.IsCommittedAsync("owner", "completed", default)).ShouldBeTrue();
            (await store.PurgeAsync("owner", TimeSpan.Zero, 10, default)).ShouldBe(1);
            var batch = await store.ClaimAsync("owner", null, TimeSpan.FromMinutes(1), default);
            batch.ShouldNotBeNull();
            batch.Id.ShouldBe("pending");
            batch.Payload.ShouldBe("batch");
        }

        private async Task<Dictionary<string, long>> IndexPartitionsAsync()
        {
            // Rebuilding a retained index would change its partition identity.
            const string sql = """
                SELECT i.name, p.partition_id
                FROM sys.indexes i
                JOIN sys.partitions p ON p.object_id = i.object_id AND p.index_id = i.index_id
                WHERE i.object_id = OBJECT_ID(@table, N'U') AND i.has_filter = 1 AND i.is_disabled = 0
                """;
            await using var observer = new SqlConnection(connection);
            await observer.OpenAsync();
            await using var command = new SqlCommand(sql, observer);
            command.Parameters.AddWithValue("@table", _table);
            await using var reader = await command.ExecuteReaderAsync();
            var partitions = new Dictionary<string, long>();
            while (await reader.ReadAsync())
                partitions.Add(reader.GetString(0), reader.GetInt64(1));
            return partitions;
        }

        private async Task ExecuteAsync(string sql)
        {
            await using var observer = new SqlConnection(connection);
            await observer.OpenAsync();
            await using var command = new SqlCommand(sql, observer);
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync() => await ExecuteAsync($"DROP TABLE IF EXISTS {_table}");
    }
}
