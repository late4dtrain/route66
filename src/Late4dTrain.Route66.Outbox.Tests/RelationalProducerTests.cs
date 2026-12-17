using System.Data;
using System.Data.Common;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Outbox.PostgreSql;
using Late4dTrain.Route66.Outbox.SqlServer;
using Late4dTrain.Route66.Outbox.Tests.Fixtures;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Outbox.Tests;

public class OutboxSchemaScriptTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ANewTableIncludesProducerOperationsAndScheduledWork(bool postgres)
    {
        var script = postgres
            ? PostgreSqlOutboxStore.GetCreateTableScript(new PostgreSqlOutboxStoreOptions())
            : SqlServerOutboxStore.GetCreateTableScript(new SqlServerOutboxStoreOptions());
        script.ShouldNotContain("ALTER TABLE", Case.Insensitive);
        script.ShouldNotContain("DROP TABLE", Case.Insensitive);
        var create = script.Split("CREATE TABLE")[1].Split(';')[0];
        create.ShouldContain("operation_data");
        create.ShouldContain("parent_id");
        create.ShouldContain("pending_children");
        create.ShouldContain("due_at_ms");
        create.ShouldContain("recovery_data");
        create.ShouldContain("quarantine_revision");
        script.ShouldContain("_parked");
        script.ShouldContain("WHERE quarantine_revision IS NOT NULL");
    }
}

[Trait("Category", "Integration")]
public class RelationalProducerTests
{
    [SkippableTheory]
    [InlineAutoData(RelationalOutboxFixture.PostgreSql)]
    [InlineAutoData(RelationalOutboxFixture.SqlServer)]
    public async Task TwoReplicasReadTheSameDueWorkWithoutClaimingIt(string variable, Guid id)
    {
        await using var scenario = new Scenario(variable, id);
        new OutboxWorkFixture(scenario.Open).Run();
    }

    [SkippableTheory]
    [InlineAutoData(RelationalOutboxFixture.PostgreSql)]
    [InlineAutoData(RelationalOutboxFixture.SqlServer)]
    public async Task SavedEventsUpgradeOnlyThroughRegisteredOutgoingMigrations(string variable, Guid id)
    {
        await using var scenario = new Scenario(variable, id);
        new SavedContractFixture(scenario.Open).Run();
    }

    [SkippableTheory]
    [InlineAutoData(RelationalOutboxFixture.PostgreSql)]
    [InlineAutoData(RelationalOutboxFixture.SqlServer)]
    public async Task QuarantineAndResumePreserveTheFailedCursorAndScheduledChild(string variable, Guid id)
    {
        await using var scenario = new Scenario(variable, id);
        await using var recovery = new OutboxRecoveryFixture(scenario.Open);
        this.Given(_ => recovery.GivenAFailedBatchAndAnOverdueSchedule())
            .When(_ => recovery.WhenTheSecondWorkerSweeps())
            .Then(_ => recovery.ThenBothFailuresAreFencedAndProtectedFromCleanup())
            .And(_ => recovery.AndResumingTheChildDoesNotReleaseTheQuarantinedParent())
            .And(_ => recovery.AndOnlyTheFailedMessageAndItsTailRunAgain())
            .And(_ => recovery.AndStaleFailuresCannotRewriteANewerLeaseOrCheckpoint())
            .And(_ => recovery.AndCorruptRecoveryDataCannotHideOrReleaseOtherQuarantines())
            .BDDfy();
    }

    [SkippableTheory]
    [InlineAutoData(RelationalOutboxFixture.PostgreSql)]
    [InlineAutoData(RelationalOutboxFixture.SqlServer)]
    public async Task BorrowedTransactionsLeaveCommitAndRollbackToTheCaller(string variable, Guid id)
    {
        await using var scenario = new Scenario(variable, id);
        this.Given(_ => scenario.GivenAProducerAndAnOrdersTable())
            .When(_ => scenario.WhenRollingBackAfterStaging())
            .Then(_ => scenario.ThenThereIsNoOrderOrOperationToDispatch())
            .And(_ => scenario.AndOnlyTheCallerRollsBackAFailedCallback())
            .And(_ => scenario.AndAfterCommitADifferentWorkerCanDeliverTheBatch())
            .And(_ => scenario.AndBorrowingADuplicateDoesNotInvokeTheCallback())
            .BDDfy();
    }

    [SkippableTheory]
    [InlineAutoData(RelationalOutboxFixture.PostgreSql)]
    [InlineAutoData(RelationalOutboxFixture.SqlServer)]
    public async Task InactiveOrUnrelatedTransactionsCannotReserveAnOperation(string variable, Guid id)
    {
        await using var scenario = new Scenario(variable, id);
        this.Given(_ => scenario.GivenAProducerAndAnOrdersTable())
            .When(_ => scenario.WhenBorrowingTheWrongDatabaseAndACompletedTransaction())
            .And(_ => scenario.AndAnInitializedFactoryCanBorrowWithoutOpeningAnotherConnection())
            .Then(_ => scenario.ThenThereIsNoOrderOrOperationToDispatch())
            .BDDfy();
    }

    [SkippableTheory]
    [InlineAutoData(RelationalOutboxFixture.PostgreSql)]
    [InlineAutoData(RelationalOutboxFixture.SqlServer)]
    public async Task OwnedOperationsReserveOnceAndRetainSchedulesUntilCancellation(string variable, Guid id)
    {
        await using var scenario = new Scenario(variable, id);
        this.Given(_ => scenario.GivenAProducerAndAnOrdersTable())
            .And(_ => scenario.AndACancelledOperationHasRolledBackAllWrites())
            .When(_ => scenario.WhenTwoProducersSubmitTheSameRequest())
            .Then(_ => scenario.ThenOneCallbackCommitsAndReturnsStableIdentities())
            .And(_ => scenario.AndCancellationRollsBackWithTheCaller())
            .And(_ => scenario.AndOnlyTheFinalCancellationAllowsExpiryAndReuse())
            .BDDfy();
    }

    [SkippableTheory]
    [InlineAutoData(RelationalOutboxFixture.PostgreSql)]
    [InlineAutoData(RelationalOutboxFixture.SqlServer)]
    public async Task ScheduledChildrenFenceStaleLeasesAndProtectTheirParent(string variable, Guid id)
    {
        await using var scenario = new Scenario(variable, id);
        this.Given(_ => scenario.GivenAProducerAndAnOrdersTable())
            .And(_ => scenario.AndAHandlerReceiptWithTwoSchedules())
            .When(_ => scenario.WhenTheDueChildLosesItsLease())
            .Then(_ => scenario.ThenAnExpiredLeaseCannotCompleteTheChild())
            .And(_ => scenario.AndOnlyTheFinalChildCanCompleteTheParent())
            .BDDfy();
    }

    [SkippableTheory]
    [InlineAutoData(RelationalOutboxFixture.PostgreSql)]
    [InlineAutoData(RelationalOutboxFixture.SqlServer)]
    public async Task RejectedCancellationLeavesDueWorkClaimableBeforeTheCallerCommits(string variable, Guid id)
    {
        await using var scenario = new Scenario(variable, id);
        this.Given(_ => scenario.GivenAProducerAndAnOrdersTable())
            .And(_ => scenario.AndAHandlerReceiptWithTwoSchedules())
            .When(_ => scenario.WhenAnOpenTransactionCannotCancelADueChild())
            .Then(_ => scenario.ThenAnotherWorkerCanClaimTheDueChild())
            .BDDfy();
    }

    [SkippableTheory]
    [InlineAutoData(RelationalOutboxFixture.PostgreSql)]
    [InlineAutoData(RelationalOutboxFixture.SqlServer)]
    public async Task RepeatedInitializationPreservesPendingBatchesAndSchedules(string variable, Guid id)
    {
        await using var scenario = new Scenario(variable, id);
        this.Given(_ => scenario.GivenAFreshTableWithAPendingBatchAndSchedule())
            .When(_ => scenario.WhenInitializingAgain())
            .Then(_ => scenario.ThenTheSavedCursorAndScheduleRemainUsable())
            .BDDfy();
    }

    public sealed record OrderPlaced(int Number) : IEvent;

    private sealed class Scenario : IAsyncDisposable, IEventHandler<OrderPlaced>
    {
        private readonly string _connection;
        private readonly bool _postgres;
        private readonly string _table;
        private readonly string _orders;
        private readonly Uri _source;
        private readonly ServiceProvider _provider;
        private readonly IBorrowedOutboxStore _store;
        private readonly string _owner;
        private readonly IProducerOutbox _producer;
        private readonly List<string> _deliveries = new();
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(40));
        private CancellationToken Token => _timeout.Token;
        private int _callbacks;
        private ProducerResult _first = null!;
        private ProducerResult _duplicate = null!;
        private OutboxBatch _expired = null!;
        private OutboxBatch? _claimed;

        public Scenario(string variable, Guid id)
        {
            var connection = Environment.GetEnvironmentVariable(variable);
            Skip.If(string.IsNullOrWhiteSpace(connection), $"Set {variable} to exercise producer transactions.");
            _postgres = variable == RelationalOutboxFixture.PostgreSql;
            _table = $"route66_producer_{id:N}";
            // Keep the connection-string registration path and pooling across replicas,
            // with a separate pool for each independently disposed scenario.
            _connection = _postgres
                ? new NpgsqlConnectionStringBuilder(connection!) { ApplicationName = _table }.ConnectionString
                : connection!;
            _orders = $"route66_orders_{id:N}";
            _source = new Uri($"urn:shop:{id:N}");
            _provider = Build();
            _store = _provider.GetRequiredService<IOutboxStore>().ShouldBeAssignableTo<IBorrowedOutboxStore>();
            _owner = _provider.GetRequiredService<OutboxDispatcher>().Owner;
            _producer = _provider.GetRequiredService<IProducerOutbox>();
        }

        public IOutboxStore Open() => _postgres
            ? new PostgreSqlOutboxStore(new PostgreSqlOutboxStoreOptions { ConnectionString = _connection, TableName = _table })
            : new SqlServerOutboxStore(new SqlServerOutboxStoreOptions { ConnectionString = _connection, TableName = _table });

        private ServiceProvider Build()
        {
            var services = new ServiceCollection();
            services.AddSingleton<IEventHandler<OrderPlaced>>(this);
            services.AddRoute66(routes =>
            {
                routes.Source = _source;
                routes.UseDirect(direct => direct.Publish<OrderPlaced>());
                routes.UseOutbox(options =>
                {
                    options.ProducerOnly = true;
                    if (_postgres)
                    {
                        options.UsePostgreSqlStore(_connection, settings => settings.TableName = _table);
                    }
                    else
                    {
                        options.UseSqlServerStore(_connection, settings => settings.TableName = _table);
                    }
                });
            });
            return services.BuildServiceProvider(validateScopes: true);
        }

        public Task HandleAsync(IMessageContext<OrderPlaced> context, CancellationToken cancellationToken)
        {
            _deliveries.Add(context.MessageId);
            return Task.CompletedTask;
        }

        private DbConnection CreateConnection() => _postgres ? new NpgsqlConnection(_connection) : new SqlConnection(_connection);

        private async Task<object?> ExecuteAsync(string sql)
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(Token);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            return await command.ExecuteScalarAsync(Token);
        }

        public async Task GivenAProducerAndAnOrdersTable()
        {
            await _store.InitializeAsync(Token);
            await ExecuteAsync($"CREATE TABLE {_orders} (order_id int NOT NULL)");
        }

        private async Task RecordAsync(IOutboxWriter writer, CancellationToken token)
        {
            Interlocked.Increment(ref _callbacks);
            var session = writer.GetRequired<IOutboxSession>();
            await using var command = session.Connection.CreateCommand();
            command.Transaction = session.Transaction;
            command.CommandText = $"INSERT INTO {_orders} (order_id) VALUES (42)";
            await command.ExecuteNonQueryAsync(token);
            await writer.SchedulePublishAsync(new OrderPlaced(42), TimeSpan.FromDays(1), token);
            await writer.PublishAsync(new OrderPlaced(42), token);
        }

        private async Task StageAsync(bool commit)
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(Token);
            await using var transaction = await connection.BeginTransactionAsync(Token);
            _first = await _producer.StageAsync(transaction, "submit", "digest", async (writer, token) =>
            {
                var session = writer.GetRequired<IOutboxSession>();
                session.Transaction.ShouldBeSameAs(transaction);
                session.Connection.ShouldBeSameAs(connection);
                await RecordAsync(writer, token);
            }, Token);
            _first.Status.ShouldBe(ProducerStatus.Staged);
            _deliveries.ShouldBeEmpty();
            if (commit)
            {
                await transaction.CommitAsync(Token);
            }
            else
            {
                await transaction.RollbackAsync(Token);
            }
            connection.State.ShouldBe(ConnectionState.Open);
        }

        public Task WhenRollingBackAfterStaging() => StageAsync(false);

        public async Task ThenThereIsNoOrderOrOperationToDispatch()
        {
            Convert.ToInt32(await ExecuteAsync($"SELECT COUNT(*) FROM {_orders}")).ShouldBe(0);
            Convert.ToInt32(await ExecuteAsync($"SELECT COUNT(*) FROM {_table}")).ShouldBe(0);
            (await _producer.FindAsync("submit", "digest", Token)).ShouldBeNull();
            (await _provider.GetRequiredService<OutboxDispatcher>().DrainAsync(Token)).ShouldBe(0);
            _deliveries.ShouldBeEmpty();
        }

        public async Task AndOnlyTheCallerRollsBackAFailedCallback()
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(Token);
            await using var transaction = await connection.BeginTransactionAsync(Token);
            await Assert.ThrowsAsync<IOException>(() =>
                _producer.StageAsync(transaction, "submit", "digest", async (writer, token) =>
                {
                    await RecordAsync(writer, token);
                    throw new IOException("The application rejected the order.");
                }, Token));

            // The caller can still observe its own pending write and decide to roll back.
            await using var check = connection.CreateCommand();
            check.Transaction = transaction;
            check.CommandText = $"SELECT COUNT(*) FROM {_orders}";
            Convert.ToInt32(await check.ExecuteScalarAsync(Token)).ShouldBe(1);
            await transaction.RollbackAsync(Token);
            await connection.CloseAsync();
            await ThenThereIsNoOrderOrOperationToDispatch();
        }

        public async Task AndACancelledOperationHasRolledBackAllWrites()
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var error = await Assert.ThrowsAsync<OperationCanceledException>(() =>
                _producer.ExecuteAsync("submit", "digest", async (writer, token) =>
                {
                    await RecordAsync(writer, token);
                    stop.Cancel();
                }, stop.Token));
            error.CancellationToken.ShouldBe(stop.Token);
            await ThenThereIsNoOrderOrOperationToDispatch();
        }

        public async Task AndAfterCommitADifferentWorkerCanDeliverTheBatch()
        {
            await StageAsync(true);
            _deliveries.ShouldBeEmpty();
            Convert.ToInt32(await ExecuteAsync($"SELECT COUNT(*) FROM {_orders}")).ShouldBe(1);
            await using var restarted = Build();
            var found = (await restarted.GetRequiredService<IProducerOutbox>().FindAsync("submit", "digest", Token)).ShouldNotBeNull();
            found.MessageIds.ShouldBe(_first.MessageIds);
            found.Schedules.ShouldBe(_first.Schedules);
            (await restarted.GetRequiredService<OutboxDispatcher>().DrainAsync(Token)).ShouldBe(1);
            _deliveries.ShouldHaveSingleItem().ShouldBe(_first.MessageIds[1]);
            (await _store.PurgeAsync(_owner, TimeSpan.Zero, 10, Token)).ShouldBe(0);
        }

        public async Task AndBorrowingADuplicateDoesNotInvokeTheCallback()
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(Token);
            await using var transaction = await connection.BeginTransactionAsync(Token);
            await Assert.ThrowsAsync<ProducerConflictException>(() =>
                _producer.StageAsync(transaction, "submit", "digest", RecordAsync, Token));
            await transaction.RollbackAsync(Token);
            _callbacks.ShouldBe(3);
        }

        public async Task WhenBorrowingTheWrongDatabaseAndACompletedTransaction()
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(Token);
            await using var transaction = await connection.BeginTransactionAsync(Token);
            IBorrowedOutboxStore wrong = _postgres
                ? new PostgreSqlOutboxStore(new PostgreSqlOutboxStoreOptions
                {
                    ConnectionString = new NpgsqlConnectionStringBuilder(_connection) { Database = _orders }.ConnectionString
                })
                : new SqlServerOutboxStore(new SqlServerOutboxStoreOptions
                {
                    ConnectionString = new SqlConnectionStringBuilder(_connection) { InitialCatalog = _orders }.ConnectionString
                });
            await Assert.ThrowsAsync<InvalidOperationException>(() => wrong.BeginBorrowedAsync(_owner, "other", transaction, Token));
            await transaction.RollbackAsync(Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _producer.StageAsync(transaction, "submit", "digest", RecordAsync, Token));
            await transaction.DisposeAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _producer.StageAsync(transaction, "submit", "digest", RecordAsync, Token));
            _callbacks.ShouldBe(0);
        }

        public async Task AndAnInitializedFactoryCanBorrowWithoutOpeningAnotherConnection()
        {
            var opens = 0;
            DbConnection Factory()
            {
                opens++;
                return CreateConnection();
            }

            IBorrowedOutboxStore store = _postgres
                ? new PostgreSqlOutboxStore(Factory, new PostgreSqlOutboxStoreOptions { TableName = _table })
                : new SqlServerOutboxStore(Factory, new SqlServerOutboxStoreOptions { TableName = _table });
            await store.InitializeAsync(Token);
            await using var connection = CreateConnection();
            await connection.OpenAsync(Token);
            await using var transaction = await connection.BeginTransactionAsync(Token);
            await using (var reservation = await store.BeginBorrowedAsync(_owner, "factory", transaction, Token))
            {
                await reservation.ShouldNotBeNull().CommitAsync(null, null, [], Token);
            }
            await transaction.RollbackAsync(Token);
            opens.ShouldBe(1);
        }

        public async Task WhenTwoProducersSubmitTheSameRequest()
        {
            await using var second = Build();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = _producer.ExecuteAsync("submit", "digest", async (writer, token) =>
            {
                await RecordAsync(writer, token);
                entered.SetResult();
                await release.Task.WaitAsync(token);
            }, Token);
            await Task.WhenAny(first, entered.Task).WaitAsync(Token);
            if (first.IsCompleted)
            {
                await first;
            }
            var duplicate = second.GetRequiredService<IProducerOutbox>().ExecuteAsync("submit", "digest", RecordAsync, Token);
            release.SetResult();
            _first = await first;
            _duplicate = await duplicate;
        }

        public async Task ThenOneCallbackCommitsAndReturnsStableIdentities()
        {
            _callbacks.ShouldBe(2); // Cancelled first attempt and the successful retry.
            _first.Status.ShouldBe(ProducerStatus.Committed);
            _duplicate.Status.ShouldBe(ProducerStatus.AlreadyCommitted);
            _duplicate.MessageIds.ShouldBe(_first.MessageIds);
            _duplicate.Schedules.ShouldBe(_first.Schedules);
            _deliveries.ShouldHaveSingleItem().ShouldBe(_first.MessageIds[1]);
            Convert.ToInt32(await ExecuteAsync($"SELECT COUNT(*) FROM {_orders}")).ShouldBe(1);
            await Assert.ThrowsAsync<ProducerConflictException>(() =>
                _producer.ExecuteAsync("submit", "different", RecordAsync, Token));
            _callbacks.ShouldBe(2);
            (await _store.PurgeAsync(_owner, TimeSpan.Zero, 10, Token)).ShouldBe(0);
        }

        public async Task AndCancellationRollsBackWithTheCaller()
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(Token);
            await using var transaction = await connection.BeginTransactionAsync(Token);
            await _producer.StageAsync(transaction, "cancel", "digest", async (writer, token) =>
            {
                (await writer.CancelAsync(_first.Schedules.Single(), token)).ShouldBeTrue();
            }, Token);
            await transaction.RollbackAsync(Token);
            (await _store.PurgeAsync(_owner, TimeSpan.Zero, 10, Token)).ShouldBe(0);
        }

        public async Task AndOnlyTheFinalCancellationAllowsExpiryAndReuse()
        {
            var handle = _first.Schedules.ShouldHaveSingleItem();
            (await _store.CancelAsync("foreign", handle.Id, Token)).ShouldBeFalse();
            (await _producer.CancelAsync(handle, Token)).ShouldBeTrue();
            (await _producer.CancelAsync(handle, Token)).ShouldBeFalse();
            (await _store.PurgeAsync(_owner, TimeSpan.Zero, 10, Token)).ShouldBe(1);
            (await _producer.FindAsync("submit", "digest", Token)).ShouldBeNull();
            var next = await _producer.ExecuteAsync("submit", "digest", RecordAsync, Token);
            next.Schedules.ShouldHaveSingleItem().ShouldNotBe(handle);
            (await _producer.CancelAsync(handle, Token)).ShouldBeFalse();
        }

        public async Task AndAHandlerReceiptWithTwoSchedules()
        {
            await using var tx = (await _store.BeginAsync(_owner, "handler", Token)).ShouldNotBeNull();
            await tx.CommitAsync(null, null, new[]
            {
                new OutboxSchedule("later", "future", DateTimeOffset.UtcNow.AddDays(1)),
                new OutboxSchedule("due", "event", DateTimeOffset.UnixEpoch.AddTicks(1))
            }, Token);
            (await ((IOutboxReceiptLookup)_store).IsCommittedAsync(_owner, "handler", Token)).ShouldBeTrue();
        }

        public async Task WhenAnOpenTransactionCannotCancelADueChild()
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(Token);
            await using var borrowed = await connection.BeginTransactionAsync(Token);
            await using var reservation = (await _store.BeginBorrowedAsync(_owner, "cancel", borrowed, Token)).ShouldNotBeNull();
            (await reservation.CancelAsync("due", Token)).ShouldBeFalse();
            _claimed = await _store.ClaimAsync(_owner, null, TimeSpan.FromMinutes(1), Token);
            await borrowed.RollbackAsync(Token);
        }

        public void ThenAnotherWorkerCanClaimTheDueChild() => _claimed.ShouldNotBeNull().Id.ShouldBe("due");

        public async Task WhenTheDueChildLosesItsLease()
        {
            var lease = TimeSpan.FromMinutes(1);
            (await _store.ClaimAsync("other", null, lease, Token)).ShouldBeNull();
            _expired = (await _store.ClaimAsync(_owner, null, lease, Token)).ShouldNotBeNull();
            _expired.Id.ShouldBe("due");
            _expired.DueAt.ShouldBe(DateTimeOffset.UnixEpoch.AddMilliseconds(1));
            await ExecuteAsync($"UPDATE {_table} SET available_at_ms = 0 WHERE lease_id IS NOT NULL");
        }

        public async Task ThenAnExpiredLeaseCannotCompleteTheChild()
        {
            (await _store.AdvanceAsync(_expired, 1, true, Token)).ShouldBeFalse();
            await _store.DeferAsync(_expired, TimeSpan.FromDays(1), Token);
            var retry = (await _store.ClaimAsync(_owner, null, TimeSpan.FromMinutes(1), Token)).ShouldNotBeNull();
            retry.Payload.ShouldBe("event");
            await _store.DeferAsync(retry, TimeSpan.Zero, Token);
            (await _store.CancelAsync(_owner, retry.Id, Token)).ShouldBeFalse();
            var lease = (await _store.ClaimAsync(_owner, null, TimeSpan.FromMinutes(1), Token)).ShouldNotBeNull();
            (await _store.AdvanceAsync(lease, 1, true, Token)).ShouldBeTrue();
            (await _store.AdvanceAsync(lease, 1, true, Token)).ShouldBeFalse();
        }

        public async Task AndOnlyTheFinalChildCanCompleteTheParent()
        {
            (await _store.PurgeAsync(_owner, TimeSpan.Zero, 10, Token)).ShouldBe(0);
            (await _store.ClaimAsync(_owner, null, TimeSpan.FromMinutes(1), Token)).ShouldBeNull();
            (await _store.CancelAsync(_owner, "later", Token)).ShouldBeTrue();
            (await _store.PurgeAsync(_owner, TimeSpan.FromDays(1), 10, Token)).ShouldBe(0);
            (await _store.PurgeAsync(_owner, TimeSpan.Zero, 10, Token)).ShouldBe(1);
        }

        public async Task GivenAFreshTableWithAPendingBatchAndSchedule()
        {
            await _store.InitializeAsync(Token);
            await using (var transaction = (await _store.BeginAsync(_owner, "submit", Token)).ShouldNotBeNull())
            {
                var schedule = new OutboxSchedule("reminder", "message", DateTimeOffset.UtcNow.AddDays(1));
                await transaction.CommitAsync("batch", "ledger", new[] { schedule }, Token);
            }
            var batch = (await _store.ClaimAsync(_owner, null, TimeSpan.FromMinutes(1), Token)).ShouldNotBeNull();
            (await _store.AdvanceAsync(batch, 1, false, Token)).ShouldBeTrue();
            await _store.DeferAsync(batch, TimeSpan.Zero, Token);
        }

        public Task WhenInitializingAgain() => _store.InitializeAsync(Token);

        public async Task ThenTheSavedCursorAndScheduleRemainUsable()
        {
            (await _store.FindOperationAsync(_owner, "submit", Token)).ShouldBe("ledger");
            var batch = (await _store.ClaimAsync(_owner, null, TimeSpan.FromMinutes(1), Token)).ShouldNotBeNull();
            batch.Id.ShouldBe("submit");
            batch.Payload.ShouldBe("batch");
            batch.DueAt.ShouldBeNull();
            batch.NextIndex.ShouldBe(1);
            (await _store.AdvanceAsync(batch, 2, true, Token)).ShouldBeTrue();
            (await _store.PurgeAsync(_owner, TimeSpan.Zero, 1, Token)).ShouldBe(0);
            (await _store.ClaimAsync(_owner, null, TimeSpan.FromMinutes(1), Token)).ShouldBeNull();
            (await _store.CancelAsync(_owner, "reminder", Token)).ShouldBeTrue();
            (await _store.PurgeAsync(_owner, TimeSpan.Zero, 1, Token)).ShouldBe(1);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _provider.DisposeAsync();
                _timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await ExecuteAsync($"DROP TABLE IF EXISTS {_orders}; DROP TABLE IF EXISTS {_table}");
            }
            finally
            {
                _timeout.Dispose();
                if (_postgres)
                {
                    await using var connection = new NpgsqlConnection(_connection);
                    NpgsqlConnection.ClearPool(connection);
                }
            }
        }
    }
}
