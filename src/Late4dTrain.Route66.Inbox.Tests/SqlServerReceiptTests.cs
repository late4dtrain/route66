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
    [AutoFixture.Xunit2.AutoData]
    public async Task ReinitializingAnExistingOutboxLeavesMissingIndexesForExplicitProvisioning(Guid id)
    {
        const string variable = RelationalInboxFixture.SqlServer;
        var value = Environment.GetEnvironmentVariable(variable);
        Skip.If(string.IsNullOrWhiteSpace(value), $"Set {variable} to run this SQL Server integration test.");
        await using var fixture = new ExistingOutbox(value!, $"r66_{id:N}");
        this.Given(_ => fixture.GivenAnOutboxMissingThePendingIndex())
            .When(_ => fixture.WhenInitializingTheExistingTable())
            .Then(_ => fixture.ThenTheProviderLeavesTheExistingIndexesAlone())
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
        private readonly SqlServerOutboxStore _store = new(new SqlServerOutboxStoreOptions
        {
            ConnectionString = connection,
            TableName = name
        });

        public async Task GivenAnOutboxMissingThePendingIndex()
        {
            await _store.InitializeAsync(default);
            await ExecuteAsync($"DROP INDEX [{name}_pending] ON [dbo].[{name}]");
        }

        public Task WhenInitializingTheExistingTable() => _store.InitializeAsync(default);

        public async Task ThenTheProviderLeavesTheExistingIndexesAlone()
        {
            var count = await ExecuteAsync($"SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.{name}') AND name = N'{name}_pending'");
            count.ShouldBe(0);
        }

        private async Task<object?> ExecuteAsync(string sql)
        {
            await using var observer = new SqlConnection(connection);
            await observer.OpenAsync();
            await using var command = new SqlCommand(sql, observer);
            return await command.ExecuteScalarAsync();
        }

        public async ValueTask DisposeAsync() => await ExecuteAsync($"DROP TABLE IF EXISTS [dbo].[{name}]");
    }
}
