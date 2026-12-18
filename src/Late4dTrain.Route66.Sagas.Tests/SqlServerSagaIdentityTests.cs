using AutoFixture.Xunit2;
using Late4dTrain.Route66.Sagas.SqlServer;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using Microsoft.Data.SqlClient;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SqlServerSagaTableScriptTests
{
    [Theory]
    [AutoData]
    public void TheCreateScriptQuotesIdentifiersAndDefinesTheWholeBinaryKey(Guid id)
    {
        var name = $"Sagas{id:N}']";
        var script = SqlServerSagaStateStore.GetCreateTableScript(new SqlServerSagaStoreOptions { TableName = name });
        script.ShouldContain($"CREATE TABLE [dbo].[{name}]]");
        script.ShouldContain($"OBJECT_ID(N'[dbo].[Sagas{id:N}'']]]'");
        script.ShouldContain("[SagaNameBytes] VARBINARY(400) NOT NULL");
        script.ShouldContain("[SagaKeyBytes] VARBINARY(500) NOT NULL");
        script.ShouldContain("PRIMARY KEY ([SagaNameBytes], [SagaKeyBytes])");
        script.ShouldNotContain("ALTER TABLE");
        script.ShouldNotContain("DROP TABLE");
    }
}

[Trait("Category", "Integration")]
public class SqlServerSagaIdentityTests
{
    [SkippableTheory]
    [AutoData]
    public void ReadPageAsync_SkipsIncompleteUtf16Identities(IdentityFixture fixture)
    {
        fixture.SkipUnlessConfigured();
        this.Given(_ => fixture.GivenAFreshTable())
            .And(_ => fixture.AndAnIncompleteBinaryKeyBeforePendingWork())
            .When(_ => fixture.WhenReadingTheFirstCandidate())
            .Then(_ => fixture.ThenTheCandidateHasACompleteIdentity())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void ExactKeysSeparateNamesAndKeysAfterRepeatedCreation(IdentityFixture fixture)
    {
        fixture.SkipUnlessConfigured();
        this.Given(_ => fixture.GivenAFreshTable())
            .And(_ => fixture.AndSimilarNamesAndKeys())
            .When(_ => fixture.WhenReopeningAndEnsuringTheTableExists())
            .Then(_ => fixture.ThenEachIdentityStillHasItsOwnState())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void AChangedIndexCannotTurnAConflictIntoAnApparentlySuccessfulInsert(IdentityFixture fixture)
    {
        fixture.SkipUnlessConfigured();
        this.Given(_ => fixture.GivenAFreshTable())
            .And(_ => fixture.AndAnIndexThatIgnoresDuplicateKeys())
            .When(_ => fixture.WhenInsertingTheSameIdentityAgain())
            .Then(_ => fixture.ThenTheDuplicateShouldConflictAndTheSchemaCheckShouldFail())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void PendingMessagesKeepExactKeysAcrossStoreRestart(IdentityFixture fixture)
    {
        fixture.SkipUnlessConfigured();
        this.Given(_ => fixture.GivenAFreshTable())
            .And(_ => fixture.AndAFailedTerminalDelivery())
            .When(_ => fixture.WhenReopeningAndEnsuringTheTableExists())
            .Then(_ => fixture.ThenRedeliveryResumesThePendingSendWithoutRepeatingTheStep())
            .BDDfy();
    }

    public sealed class IdentityFixture
    {
        private readonly SqlServerSagaStoreOptions _options = new() { TableName = DurableStores.FreshName("Sagas") };
        private readonly SagaTerminalRedeliveryTests.Recorder _recorder = new();
        private SqlServerSagaStateStore _store = null!;
        private StoredSagaState _pending = null!;
        private string _activeVersion = null!;
        private Exception? _duplicate;
        private SagaKeyPage? _firstPage;

        public void SkipUnlessConfigured()
        {
            var reason = DurableStores.Unavailable(DurableStores.SqlServerVariable, "SQL Server");
            Skip.If(reason is not null, reason);
        }

        public async Task GivenAFreshTable()
        {
            _options.ConnectionString = DurableStores.ConnectionString(DurableStores.SqlServerVariable)!;
            _store = new SqlServerSagaStateStore(_options);
            (await Assert.ThrowsAsync<SqlException>(() => _store.ValidateSchemaAsync())).Number.ShouldBe(51066);
            await _store.EnsureCreatedAsync();
            await _store.ValidateSchemaAsync();
        }

        public async Task AndSimilarNamesAndKeys()
        {
            await _store.InsertAsync("shop", "AbC", new SagaRecord("1", null, null));
            await _store.InsertAsync("Shop", "AbC", new SagaRecord("2", null, null));
            await _store.InsertAsync("shop", "abc", new SagaRecord("3", null, null));
            await _store.InsertAsync("shop", "AbC ", new SagaRecord("4", null, null));
        }

        public async Task AndAnIncompleteBinaryKeyBeforePendingWork()
        {
            await _store.InsertAsync("checkout", "valid", new SagaRecord(null, "[]", null));
            await using var session = new SqlConnection(_options.ConnectionString);
            await session.OpenAsync();
            await using var command = new SqlCommand($@"INSERT INTO [dbo].[{_options.TableName}]
    ([SagaNameBytes], [SagaKeyBytes], [UnsentMessages], [Version], [CreatedAt], [UpdatedAt])
VALUES (CONVERT(VARBINARY(400), N'checkout'), 0x21, N'[]', 1, SYSUTCDATETIME(), SYSUTCDATETIME())", session);
            await command.ExecuteNonQueryAsync();
        }

        public async Task WhenReadingTheFirstCandidate() =>
            _firstPage = await ((ISagaPageQuery)_store).ReadPageAsync("checkout", SagaPageKind.Pending,
                DateTimeOffset.MaxValue, null, null, 1);

        public void ThenTheCandidateHasACompleteIdentity() =>
            _firstPage!.Items.ShouldHaveSingleItem().Key.ShouldBe("valid");

        public async Task WhenReopeningAndEnsuringTheTableExists()
        {
            _store = new SqlServerSagaStateStore(_options);
            await _store.EnsureCreatedAsync();
        }

        public async Task ThenEachIdentityStillHasItsOwnState()
        {
            (await _store.FindAsync("shop", "AbC")).ShouldNotBeNull().State.ShouldBe("1");
            (await _store.FindAsync("Shop", "AbC")).ShouldNotBeNull().State.ShouldBe("2");
            (await _store.FindAsync("shop", "abc")).ShouldNotBeNull().State.ShouldBe("3");
            (await _store.FindAsync("shop", "AbC ")).ShouldNotBeNull().State.ShouldBe("4");
            (await _store.FindAsync("shop ", "AbC")).ShouldBeNull();
        }

        public async Task AndAnIndexThatIgnoresDuplicateKeys()
        {
            _activeVersion = await _store.InsertAsync("checkout", "active", new SagaRecord("{}", null, null));
            // SQL Server requires recreating the constraint to change IGNORE_DUP_KEY on its index.
            var table = _options.TableName;
            await using var session = new SqlConnection(_options.ConnectionString);
            await session.OpenAsync();
            await using var command = new SqlCommand($@"ALTER TABLE [dbo].[{table}] DROP CONSTRAINT [PK_{table}];
ALTER TABLE [dbo].[{table}] ADD CONSTRAINT [PK_{table}]
    PRIMARY KEY ([SagaNameBytes], [SagaKeyBytes]) WITH (IGNORE_DUP_KEY = ON);", session);
            await command.ExecuteNonQueryAsync();
        }

        public async Task WhenInsertingTheSameIdentityAgain() =>
            _duplicate = await Record.ExceptionAsync(() => _store.InsertAsync("checkout", "active", new SagaRecord(null, "[]", null)));

        public async Task ThenTheDuplicateShouldConflictAndTheSchemaCheckShouldFail()
        {
            _duplicate.ShouldBeOfType<SagaConflictException>();
            (await _store.FindAsync("checkout", "active")).ShouldNotBeNull().Version.ShouldBe(_activeVersion);
            (await Assert.ThrowsAsync<SqlException>(() => _store.ValidateSchemaAsync())).Number.ShouldBe(51066);
            var reopened = new SqlServerSagaStateStore(_options);
            (await Assert.ThrowsAsync<SqlException>(() => reopened.EnsureCreatedAsync())).Number.ShouldBe(51066);
            (await Assert.ThrowsAsync<SqlException>(() => reopened.FindAsync("checkout", "active"))).Number.ShouldBe(51066);
        }

        public async Task AndAFailedTerminalDelivery() =>
            _pending = await SagaTerminalRedeliveryTests.StartAndFailAsync(_store, _recorder);

        public async Task ThenRedeliveryResumesThePendingSendWithoutRepeatingTheStep()
        {
            var key = SagaKeyFormat.Default.Format(SagaKeyFormatTests.First);
            (await _store.FindAsync("checkout", key)).ShouldBeEquivalentTo(_pending);
            await SagaTerminalRedeliveryTests.RedeliverAfterRestartAsync(_store, _recorder);
        }
    }
}
