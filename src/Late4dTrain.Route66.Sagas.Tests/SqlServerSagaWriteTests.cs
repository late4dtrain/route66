using AutoFixture.Xunit2;
using Late4dTrain.Route66.Sagas.SqlServer;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using Microsoft.Data.SqlClient;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

[Trait("Category", "Integration")]
public class SqlServerSagaWriteTests
{
    [SkippableTheory]
    [AutoData]
    public void NoCountCannotHideAnOptimisticConflict(WriteFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();
        this.Given(_ => fixture.GivenARecordAndSuppressedRowCounts())
            .When(_ => fixture.WhenTwoStaleWritesCompeteWithAnUpdate())
            .Then(_ => fixture.ThenTheStaleWritesMustConflict())
            .And(_ => fixture.AndTheNewVersionCanBeDeleted())
            .BDDfy();
    }

    [SkippableTheory]
    [AutoData]
    public void ProvisioningAQuotedIdentifierTwiceLeavesOneWorkingIndex(WriteFixture fixture)
    {
        fixture.SkipUnlessTheStoreIsAvailable();
        this.Given(_ => fixture.GivenANameContainingClosingBracketsAndQuotes())
            .When(_ => fixture.WhenTheStoreIsInitializedTwice())
            .Then(_ => fixture.ThenARecordCanBeSaved())
            .BDDfy();
    }

    public sealed class WriteFixture
    {
        private readonly SagaRecord _record = new("{}", null, null);
        private readonly string _key = Guid.NewGuid().ToString();
        private SqlServerSagaStateStore _store = null!;
        private string _first = null!;
        private string _updated = null!;
        private Exception? _staleUpdate;
        private Exception? _staleDelete;

        public void SkipUnlessTheStoreIsAvailable()
        {
            var reason = DurableStores.Unavailable(DurableStores.SqlServerVariable, "SQL Server");
            Skip.If(reason is not null, reason);
        }

        public async Task GivenARecordAndSuppressedRowCounts()
        {
            _store = new SqlServerSagaStateStore(new SqlServerSagaStoreOptions
            {
                TableName = DurableStores.FreshName("Sagas")
            }, OpenWithNoCount);

            await _store.EnsureCreatedAsync();
            _first = await _store.InsertAsync("checkout", _key, _record);
        }

        private static SqlConnection OpenWithNoCount()
        {
            var connection = new SqlConnection(DurableStores.ConnectionString(DurableStores.SqlServerVariable));
            try
            {
                connection.Open();
                using var command = new SqlCommand("SET NOCOUNT ON", connection);
                command.ExecuteNonQuery();
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        public async Task WhenTwoStaleWritesCompeteWithAnUpdate()
        {
            _updated = await _store.UpdateAsync("checkout", _key, _record, _first);
            _staleUpdate = await Record.ExceptionAsync(() => _store.UpdateAsync("checkout", _key, _record, _first));
            _staleDelete = await Record.ExceptionAsync(() => _store.DeleteAsync("checkout", _key, _first));
        }

        public void ThenTheStaleWritesMustConflict()
        {
            _staleUpdate.ShouldBeOfType<SagaConflictException>();
            _staleDelete.ShouldBeOfType<SagaConflictException>();
        }

        public async Task AndTheNewVersionCanBeDeleted()
        {
            (await _store.FindAsync("checkout", _key)).ShouldNotBeNull().Version.ShouldBe(_updated);
            await _store.DeleteAsync("checkout", _key, _updated);
            (await _store.FindAsync("checkout", _key)).ShouldBeNull();
        }

        public void GivenANameContainingClosingBracketsAndQuotes() =>
            _store = new SqlServerSagaStateStore(new SqlServerSagaStoreOptions
            {
                ConnectionString = DurableStores.ConnectionString(DurableStores.SqlServerVariable)!,
                TableName = DurableStores.FreshName("My]Sagas'")
            });

        public async Task WhenTheStoreIsInitializedTwice()
        {
            await _store.EnsureCreatedAsync();
            await _store.EnsureCreatedAsync();
        }

        public async Task ThenARecordCanBeSaved()
        {
            var version = await _store.InsertAsync("checkout", _key, _record);
            (await _store.FindAsync("checkout", _key)).ShouldNotBeNull().Version.ShouldBe(version);
        }
    }
}
