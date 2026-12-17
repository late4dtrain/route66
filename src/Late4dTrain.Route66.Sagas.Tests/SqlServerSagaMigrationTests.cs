using System.Data;
using System.Globalization;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Sagas.SqlServer;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using Microsoft.Data.SqlClient;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SqlServerSagaMigrationScriptTests
{
    [Fact]
    public void ScriptsQuoteIdentifiersAndRequireAnExplicitCopyToAnotherTable()
    {
        var source = new SqlServerSagaStoreOptions { TableName = "old']" };
        var target = new SqlServerSagaStoreOptions { TableName = "new']", UseExactKeys = true };
        var preview = SqlServerSagaMigration.GetScript(source, target);
        preview.ShouldContain("[dbo].[old']]]");
        preview.ShouldContain("N'[dbo].[new'']]]'");
        preview.ShouldNotContain("INSERT INTO [dbo]");
        var copy = SqlServerSagaMigration.GetScript(source, target, apply: true);
        copy.ShouldContain("INSERT INTO [dbo].[new']]]");
        copy.ShouldNotContain("DELETE");
        copy.ShouldNotContain("DROP TABLE");
        Assert.Throws<ArgumentException>(() => SqlServerSagaMigration.GetScript(target, source));
        target.TableName = source.TableName;
        Assert.Throws<ArgumentException>(() => SqlServerSagaMigration.GetScript(source, target));
    }
}

[Trait("Category", "Integration")]
public class SqlServerSagaMigrationTests
{
    [SkippableTheory]
    [AutoData]
    public async Task AChangedIndexCannotTurnAConflictIntoAnApparentlySuccessfulInsert(MigrationFixture fixture)
    {
        fixture.SkipUnlessConfigured();
        await using (fixture)
        {
            this.Given(_ => fixture.GivenACaseInsensitiveTableAndAnEmptyExactTable())
                .And(_ => fixture.AndAnIndexThatIgnoresDuplicateKeys())
                .When(_ => fixture.WhenInsertingTheSameIdentityAgain())
                .Then(_ => fixture.ThenTheDuplicateShouldConflictAndTheSchemaCheckShouldFail())
                .BDDfy();
        }
    }

    [SkippableTheory]
    [AutoData]
    public async Task ExactKeysRequireTheCorrectSchemaAndProtectBothNamesAndKeys(MigrationFixture fixture)
    {
        fixture.SkipUnlessConfigured();
        await using (fixture)
        {
            this.Given(_ => fixture.GivenACaseInsensitiveTableAndAnEmptyExactTable())
                .When(_ => fixture.WhenReadingCaseVariantsFromBothLayouts())
                .Then(_ => fixture.ThenOnlyTheLegacyLookupShouldMatch())
                .And(_ => fixture.AndMismatchedLayoutsFailBeforeAnyChange())
                .BDDfy();
        }
    }

    [SkippableTheory]
    [AutoData]
    public async Task CopyChecksTheWholeMappingPreservesVersionsAndRecoversADuplicate(MigrationFixture fixture)
    {
        fixture.SkipUnlessConfigured();
        await using (fixture)
        {
            this.Given(_ => fixture.GivenACaseInsensitiveTableAndAnEmptyExactTable())
                .And(_ => fixture.AndAnActiveRowAndAFailedTerminalDelivery())
                .When(_ => fixture.WhenPreviewingAndApplyingInvalidMappings())
                .Then(_ => fixture.ThenBothTablesShouldBeUnchanged())
                .And(_ => fixture.AndACompleteMappingCanBeAppliedTwice())
                .And(_ => fixture.AndRedeliveryCompletesThePendingSendWithoutRepeatingTheStep())
                .BDDfy();
        }
    }

    public sealed class MigrationFixture : IAsyncDisposable
    {
        private readonly SqlServerSagaStoreOptions _source = new() { TableName = DurableStores.FreshName("Legacy") };
        private readonly SqlServerSagaStoreOptions _destination = new() { TableName = DurableStores.FreshName("Exact"), UseExactKeys = true };
        private readonly SagaTerminalRedeliveryTests.Recorder _recorder = new();
        private readonly string _old = SagaKeyFormat.Legacy.Format(SagaKeyFormatTests.First);
        private readonly string _new = SagaKeyFormat.UtcDateTime.Format(SagaKeyFormatTests.First);
        private SqlConnection _session = null!;
        private SqlServerSagaStateStore _legacy = null!;
        private SqlServerSagaStateStore _exact = null!;
        private StoredSagaState _pending = null!;
        private string _activeVersion = null!;
        private StoredSagaState? _oldMatch;
        private StoredSagaState? _exactMatch;
        private Exception? _duplicate;

        public void SkipUnlessConfigured()
        {
            var reason = DurableStores.Unavailable(DurableStores.SqlServerVariable, "SQL Server");
            Skip.If(reason is not null, reason);
        }

        public async Task GivenACaseInsensitiveTableAndAnEmptyExactTable()
        {
            _source.ConnectionString = _destination.ConnectionString = DurableStores.ConnectionString(DurableStores.SqlServerVariable)!;
            _session = new SqlConnection(_source.ConnectionString);
            await _session.OpenAsync();
            _legacy = new SqlServerSagaStateStore(_source);
            _exact = new SqlServerSagaStateStore(_destination);
            var script = SqlServerSagaStateStore.GetCreateTableScript(_source)
                .Replace("NVARCHAR(200) NOT NULL", "NVARCHAR(200) COLLATE Latin1_General_100_CI_AS NOT NULL")
                .Replace("NVARCHAR(250) NOT NULL", "NVARCHAR(250) COLLATE Latin1_General_100_CI_AS NOT NULL");
            await ExecuteAsync(script);
            await _legacy.ValidateSchemaAsync();
            await _exact.EnsureCreatedAsync();
            await _exact.EnsureCreatedAsync();
            await _exact.ValidateSchemaAsync();
        }

        public async Task AndAnIndexThatIgnoresDuplicateKeys()
        {
            _activeVersion = await _exact.InsertAsync("checkout", "active", new SagaRecord("{}", null, null));
            // SQL Server requires recreating the constraint to change IGNORE_DUP_KEY on its index.
            var table = _destination.TableName;
            await ExecuteAsync($@"ALTER TABLE [dbo].[{table}] DROP CONSTRAINT [PK_{table}];
ALTER TABLE [dbo].[{table}] ADD CONSTRAINT [PK_{table}]
    PRIMARY KEY ([SagaNameBytes], [SagaKeyBytes]) WITH (IGNORE_DUP_KEY = ON);");
        }

        public async Task WhenInsertingTheSameIdentityAgain() =>
            _duplicate = await Record.ExceptionAsync(() => _exact.InsertAsync("checkout", "active", new SagaRecord(null, "[]", null)));

        public async Task ThenTheDuplicateShouldConflictAndTheSchemaCheckShouldFail()
        {
            _duplicate.ShouldBeOfType<SagaConflictException>();
            (await _exact.FindAsync("checkout", "active")).ShouldNotBeNull().Version.ShouldBe(_activeVersion);
            (await Assert.ThrowsAsync<SqlException>(() => _exact.ValidateSchemaAsync())).Number.ShouldBe(51066);
        }

        public async Task WhenReadingCaseVariantsFromBothLayouts()
        {
            foreach (var store in new[] { _legacy, _exact })
            {
                await store.InsertAsync("shop", "AbC", new SagaRecord("{}", null, null));
            }
            _oldMatch = await _legacy.FindAsync("Shop", "abc");
            _exactMatch = await _exact.FindAsync("Shop", "abc");
        }

        public void ThenOnlyTheLegacyLookupShouldMatch()
        {
            _oldMatch.ShouldNotBeNull();
            _exactMatch.ShouldBeNull();
        }

        public async Task AndMismatchedLayoutsFailBeforeAnyChange()
        {
            _source.UseExactKeys = true;
            _destination.UseExactKeys = false;
            foreach (var options in new[] { _source, _destination })
            {
                var wrong = new SqlServerSagaStateStore(options);
                (await Assert.ThrowsAsync<SqlException>(() => wrong.ValidateSchemaAsync())).Number.ShouldBe(51066);
                (await Assert.ThrowsAsync<SqlException>(() => wrong.EnsureCreatedAsync())).Number.ShouldBe(51066);
                (await Assert.ThrowsAsync<SqlException>(() => wrong.FindAsync("shop", "AbC"))).Number.ShouldBe(51066);
            }
            (await _legacy.FindAsync("shop", "AbC")).ShouldNotBeNull();
            (await _exact.FindAsync("shop", "AbC")).ShouldNotBeNull();
        }

        public async Task AndAnActiveRowAndAFailedTerminalDelivery()
        {
            _pending = await SagaTerminalRedeliveryTests.StartAndFailAsync(_legacy, _recorder);
            _activeVersion = await _legacy.InsertAsync("checkout", "active", new SagaRecord("{}", null, null));
            await ExecuteAsync(SqlServerSagaMigration.CreateMappingTable);
        }

        public async Task WhenPreviewingAndApplyingInvalidMappings()
        {
            await AddKeyAsync(_old, _pending.Version, _new);
            await PreviewAsync(mappings: 1, missing: 1, ambiguous: 0, collisions: 0);
            await ExpectInvalidAsync();
            await AddKeyAsync(_old, _pending.Version, "another");
            await PreviewAsync(mappings: 2, missing: 1, ambiguous: 1, collisions: 0);
            await ExpectInvalidAsync();
            await ExecuteAsync("TRUNCATE TABLE #Route66SagaKeys");
            await AddKeyAsync(_old, _pending.Version, _new);
            await AddKeyAsync("active", _activeVersion, _new);
            await PreviewAsync(mappings: 2, missing: 0, ambiguous: 0, collisions: 1);
            await ExpectInvalidAsync();
            await ExecuteAsync("TRUNCATE TABLE #Route66SagaKeys");
            await AddKeyAsync(_old, _pending.Version, _new);
            await AddKeyAsync("active", "-1", "active");
            await ExpectInvalidAsync();
            await ExecuteAsync("TRUNCATE TABLE #Route66SagaKeys");
            await AddKeyAsync("active", _activeVersion, new string('x', 251));
            (await Assert.ThrowsAsync<SqlException>(ApplyAsync)).Number.ShouldBe(51067);
        }

        private async Task ExpectInvalidAsync() =>
            (await Assert.ThrowsAsync<SqlException>(ApplyAsync)).Number.ShouldBe(51069);

        public async Task ThenBothTablesShouldBeUnchanged()
        {
            (await _legacy.FindAsync("checkout", _old)).ShouldBeEquivalentTo(_pending);
            (await _legacy.FindAsync("checkout", "active")).ShouldNotBeNull().Version.ShouldBe(_activeVersion);
            (await _exact.FindAsync("checkout", _new)).ShouldBeNull();
            (await _exact.FindAsync("checkout", "active")).ShouldBeNull();
        }

        public async Task AndACompleteMappingCanBeAppliedTwice()
        {
            await ExecuteAsync("TRUNCATE TABLE #Route66SagaKeys");
            await AddKeyAsync(_old, _pending.Version, _new);
            await AddKeyAsync("active", _activeVersion, "active");
            await PreviewAsync(mappings: 2, missing: 0, ambiguous: 0, collisions: 0);
            await ThenBothTablesShouldBeUnchanged();
            await ApplyAsync();
            await ApplyAsync();
            (await _exact.FindAsync("checkout", _new)).ShouldBeEquivalentTo(_pending);
            (await _exact.FindAsync("checkout", "active")).ShouldNotBeNull().Version.ShouldBe(_activeVersion);
        }

        public async Task AndRedeliveryCompletesThePendingSendWithoutRepeatingTheStep()
        {
            await SagaTerminalRedeliveryTests.RedeliverAfterMigrationAsync(_exact, _recorder);
            (await Assert.ThrowsAsync<SqlException>(ApplyAsync)).Number.ShouldBe(51070);
            await _exact.DeleteAsync("checkout", "active", _activeVersion);
            (await Assert.ThrowsAsync<SqlException>(ApplyAsync)).Number.ShouldBe(51070);
            (await _exact.FindAsync("checkout", _new)).ShouldBeNull();
            (await _legacy.FindAsync("checkout", _old)).ShouldBeEquivalentTo(_pending);
        }

        private async Task AddKeyAsync(string oldKey, string version, string newKey)
        {
            await using var command = new SqlCommand("INSERT INTO #Route66SagaKeys VALUES (N'checkout', @old, @version, @new)", _session);
            command.Parameters.Add("@old", SqlDbType.NVarChar, -1).Value = oldKey;
            command.Parameters.Add("@version", SqlDbType.BigInt).Value = long.Parse(version, CultureInfo.InvariantCulture);
            command.Parameters.Add("@new", SqlDbType.NVarChar, -1).Value = newKey;
            await command.ExecuteNonQueryAsync();
        }

        private async Task PreviewAsync(long mappings, long missing, long ambiguous, long collisions)
        {
            await using var command = new SqlCommand(SqlServerSagaMigration.GetScript(_source, _destination), _session);
            await using var reader = await command.ExecuteReaderAsync();
            (await reader.ReadAsync()).ShouldBeTrue();
            var actual = Enumerable.Range(0, reader.FieldCount).Select(reader.GetInt64).ToArray();
            actual.ShouldBe(new[] { 1L, 1L, 0L, mappings, missing, ambiguous, collisions });
        }

        private Task ApplyAsync() => ExecuteAsync(SqlServerSagaMigration.GetScript(_source, _destination, apply: true));

        private async Task ExecuteAsync(string script)
        {
            await using var command = new SqlCommand(script, _session);
            await command.ExecuteNonQueryAsync();
        }

        public ValueTask DisposeAsync() => _session?.DisposeAsync() ?? default;
    }
}
