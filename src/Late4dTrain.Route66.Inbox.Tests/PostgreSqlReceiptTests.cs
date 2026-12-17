using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Inbox.Tests.Fixtures;
using Npgsql;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Inbox.Tests;

[Trait("Category", "Integration")]
public class PostgreSqlReceiptTests
{
    // Keep pooled socket I/O on the thread pool through BDDfy steps and asynchronous cleanup.
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task QuotedTableAndPooledConnectionsPreserveReceiptSemantics(bool useOutbox) =>
        Task.Run(async () =>
        {
            const string variable = RelationalInboxFixture.PostgreSql;
            var value = Environment.GetEnvironmentVariable(variable);
            Skip.If(string.IsNullOrWhiteSpace(value), $"Set {variable} to run this PostgreSQL integration test.");
            var name = $"r66_\"'{Guid.NewGuid():N}";
            var table = $"\"public\".\"{name.Replace("\"", "\"\"")}\"";
            await using var fixture = new RelationalReceiptFixture(() => new NpgsqlConnection(value), table);

            Action<Route66Builder> register = routes =>
            {
                if (useOutbox)
                {
                    routes.UseOutbox(options => options.UsePostgreSqlStore(value!, store => store.TableName = name));
                }
                else
                {
                    routes.UseInbox(options => options.UsePostgreSqlStore(value!, store => store.TableName = name));
                }
            };

            this.Given(_ => fixture.GivenTwoConcurrentInitializers(register))
                .When(_ => fixture.WhenOneAttemptRollsBackAndAnotherCommits())
                .Then(_ => fixture.ThenOnlyTheCommitSurvives())
                .And(_ => fixture.ThenOnlyTheCompletedReceiptCanExpire())
                .BDDfy();
        });
}
