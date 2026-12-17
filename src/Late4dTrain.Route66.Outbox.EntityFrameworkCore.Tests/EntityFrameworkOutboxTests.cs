using AutoFixture.Xunit2;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Outbox.EntityFrameworkCore.Tests;

public class EntityFrameworkOutboxTests
{
    [Theory]
    [AutoData]
    public async Task AnExplicitTransactionIsRequiredBeforeUserCodeRuns(Guid key)
    {
        await using var fixture = new Scenario();
        this.Given(_ => fixture.GivenAContextWithoutATransaction())
            .When(_ => fixture.WhenStagingAsync(key))
            .Then(_ => fixture.ThenTheCallbackWasRejectedBeforeOpeningAConnection())
            .BDDfy();
    }

    private sealed class Scenario : IAsyncDisposable
    {
        private readonly ServiceProvider _provider = new ServiceCollection().AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:route66:ef-tests");
            routes.UseOutbox(options =>
            {
                options.ProducerOnly = true;
                options.UseSqlServerStore(() => throw new IOException("No connection should be opened."));
            });
        }).BuildServiceProvider();

        private DbContext _context = null!;
        private Exception? _failure;
        private bool _called;

        public void GivenAContextWithoutATransaction() =>
            _context = new DbContext(new DbContextOptionsBuilder().UseSqlServer().Options);

        public async Task WhenStagingAsync(Guid key)
        {
            var producer = _provider.GetRequiredService<IProducerOutbox>();
            _failure = await Record.ExceptionAsync(() => producer.StageAsync(_context, key.ToString(), "request", (_, _) =>
            {
                _called = true;
                return Task.CompletedTask;
            }));
        }

        public void ThenTheCallbackWasRejectedBeforeOpeningAConnection()
        {
            _failure.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("transaction");
            _called.ShouldBeFalse();
            _context.Database.GetDbConnection().State.ShouldBe(System.Data.ConnectionState.Closed);
        }

        public async ValueTask DisposeAsync()
        {
            await _context.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }
}
