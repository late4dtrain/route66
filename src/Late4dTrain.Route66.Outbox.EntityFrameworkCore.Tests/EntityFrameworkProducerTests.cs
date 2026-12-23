using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Outbox.EntityFrameworkCore.Tests;

[Trait("Category", "Integration")]
public class EntityFrameworkProducerTests
{
    private const string PostgreSql = "ROUTE66_POSTGRESQL_CONNECTION_STRING";
    private const string SqlServer = "ROUTE66_SQLSERVER_CONNECTION_STRING";

    [SkippableTheory]
    [InlineAutoData(PostgreSql)]
    [InlineAutoData(SqlServer)]
    public async Task RetryingTheWholeTransactionCommitsOneOrderAndOneBatch(string variable, Guid orderId)
    {
        var connection = SqlTestDatabase.Settings(variable);
        Skip.If(string.IsNullOrWhiteSpace(connection), $"Set {variable} to run the EF Core outbox test.");
        await using var fixture = new Scenario(variable == PostgreSql, connection!, orderId);
        this.Given(_ => fixture.GivenAnOrderTableAndAProducerAsync())
            .When(_ => fixture.WhenRetryingWithAFreshContextAfterRollbackAsync())
            .Then(_ => fixture.ThenASeparateReaderSeesOnlyTheSecondAttemptAsync())
            .And(_ => fixture.AndADuplicateCannotRepeatTheBusinessCallbackAsync())
            .And(_ => fixture.AndOnlyTheCommittedMessagesCanBeDeliveredOrCancelledAsync())
            .BDDfy();
    }

    public sealed record Submitted(Guid OrderId) : IEvent;
    private sealed class Order
    {
        public Guid Id { get; set; }
    }

    private sealed class Orders(DbContextOptions<Orders> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder) =>
            builder.Entity<Order>().ToTable("route66_ef_orders").Property(x => x.Id).HasColumnName("id");
    }

    // Force one transient failure after SaveChanges and staging but before commit.
    private sealed class RetryOnce(DbContext context) : ExecutionStrategy(context, 1, TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is IOException;
    }

    private sealed class Scenario(bool postgres, string connection, Guid orderId) : IAsyncDisposable, IEventHandler<Submitted>
    {
        private const string Fingerprint = "submit-order-v1";
        private readonly string _key = orderId.ToString("N");
        private Orders CreateContext() => new((postgres
            ? new DbContextOptionsBuilder<Orders>().UseNpgsql(connection)
            : new DbContextOptionsBuilder<Orders>().UseSqlServer(SqlTestDatabase.Connect(), contextOwnsConnection: true)).Options);
        private readonly List<ProducerResult> _attempts = new();
        private readonly List<string> _delivered = new();
        private ServiceProvider _provider = null!;
        private IProducerOutbox _producer = null!;
        private int _callbacks;
        private bool _tableReady;

        public async Task GivenAnOrderTableAndAProducerAsync()
        {
            await using var db = CreateContext();
            await db.Database.ExecuteSqlRawAsync(postgres
                ? "CREATE TABLE IF NOT EXISTS route66_ef_orders (id uuid PRIMARY KEY)"
                : "IF OBJECT_ID('route66_ef_orders', 'U') IS NULL CREATE TABLE route66_ef_orders (id uniqueidentifier PRIMARY KEY)");
            _tableReady = true;
            var services = new ServiceCollection();
            services.AddSingleton<IEventHandler<Submitted>>(this);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri($"urn:route66:ef-tests:{_key}");
                routes.UseDirect(direct => direct.Publish<Submitted>());
                routes.UseOutbox(options =>
                {
                    options.ProducerOnly = true;
                    if (postgres)
                    {
                        options.UsePostgreSqlStore(connection);
                    }
                    else
                    {
                        options.UseSqlServerStore(SqlTestDatabase.Connect);
                    }
                });
            });
            _provider = services.BuildServiceProvider(validateScopes: true);
            await _provider.GetRequiredService<IOutboxStore>().InitializeAsync(default);
            _producer = _provider.GetRequiredService<IProducerOutbox>();
        }

        public async Task WhenRetryingWithAFreshContextAfterRollbackAsync()
        {
            await using var bootstrap = CreateContext();
            await new RetryOnce(bootstrap).ExecuteAsync(async () =>
            {
                await using var db = CreateContext();
                await using var transaction = await db.Database.BeginTransactionAsync();
                var result = await _producer.StageAsync(db, _key, Fingerprint, async (writer, token) =>
                {
                    _callbacks++;
                    writer.GetRequired<IOutboxSession>().Transaction.ShouldBeSameAs(transaction.GetDbTransaction());
                    db.Add(new Order { Id = orderId });
                    (await db.SaveChangesAsync(token)).ShouldBe(1);
                    await writer.PublishAsync(new Submitted(orderId), token);
                    await writer.SchedulePublishAsync(new Submitted(orderId), TimeSpan.FromDays(1), token);
                });
                result.Status.ShouldBe(ProducerStatus.Staged);
                db.Database.CurrentTransaction.ShouldBeSameAs(transaction);
                _delivered.ShouldBeEmpty();
                _attempts.Add(result);
                if (_attempts.Count == 1)
                {
                    await transaction.RollbackAsync();
                    throw new IOException("Retry the application transaction with the same key.");
                }
                await transaction.CommitAsync();
            });
        }

        public async Task ThenASeparateReaderSeesOnlyTheSecondAttemptAsync()
        {
            _attempts.Count.ShouldBe(2);
            await using var reader = CreateContext();
            (await reader.Set<Order>().CountAsync(order => order.Id == orderId)).ShouldBe(1);
            var found = (await _producer.FindAsync(_key, Fingerprint)).ShouldNotBeNull();
            found.MessageIds.ShouldBe(_attempts[1].MessageIds);
            found.Schedules.ShouldBe(_attempts[1].Schedules);
            _delivered.ShouldBeEmpty();
        }

        public async Task AndADuplicateCannotRepeatTheBusinessCallbackAsync()
        {
            await using var db = CreateContext();
            await using var transaction = await db.Database.BeginTransactionAsync();
            await Assert.ThrowsAsync<ProducerConflictException>(() => _producer.StageAsync(db, _key, Fingerprint, (_, _) =>
            {
                _callbacks++;
                return Task.CompletedTask;
            }));
            await transaction.RollbackAsync();
            _callbacks.ShouldBe(2);
        }

        public async Task AndOnlyTheCommittedMessagesCanBeDeliveredOrCancelledAsync()
        {
            (await _producer.CancelAsync(_attempts[0].Schedules.Single())).ShouldBeFalse();
            (await _producer.CancelAsync(_attempts[1].Schedules.Single())).ShouldBeTrue();
            (await _provider.GetRequiredService<OutboxDispatcher>().DrainAsync()).ShouldBe(1);
            _delivered.ShouldHaveSingleItem().ShouldBe(_attempts[1].MessageIds[0]);
        }

        public Task HandleAsync(IMessageContext<Submitted> context, CancellationToken cancellationToken)
        {
            context.Message.OrderId.ShouldBe(orderId);
            _delivered.Add(context.MessageId);
            return Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            if (_provider is not null)
            {
                await _provider.DisposeAsync();
            }
            if (_tableReady)
            {
                await using var db = CreateContext();
                await db.Set<Order>().Where(order => order.Id == orderId).ExecuteDeleteAsync();
            }
        }
    }
}
