using AutoFixture.Xunit2;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Outbox.Tests;

public class OutboxStoreOwnershipTests
{
    [Fact]
    public async Task DeliveryTimeoutRequiresRenewalSupport()
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes => routes.UseOutbox(options =>
        {
            options.DeliveryTimeout = TimeSpan.FromSeconds(60);
            options.UseStore<DisposableStore>();
        }));
        await using var provider = services.BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<OutboxDispatcher>())
            .Message.ShouldContain(nameof(IOutboxLeaseStore));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuarantineRequiresAnExplicitStoreCapability(bool enable)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:orders");
            routes.UseOutbox(options =>
            {
                options.MaxDeliveryAttempts = enable ? 2 : null;
                options.UseStore<DisposableStore>();
            });
        });
        await using var provider = services.BuildServiceProvider();
        if (enable)
        {
            Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<OutboxDispatcher>())
                .Message.ShouldContain(nameof(IOutboxRecoveryStore));
        }
        else
        {
            provider.GetRequiredService<OutboxDispatcher>().ShouldNotBeNull();
            provider.GetService<OutboxRecovery>().ShouldBeNull();
        }
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void ACallerProvidedStoreOutlivesBothProviders(bool disposeAsync, OwnershipFixture fixture)
    {
        this.Given(_ => fixture.GivenACallerProvidedStore())
            .When(_ => fixture.WhenTwoProvidersResolveTheStoreAndShutDown(disposeAsync))
            .Then(_ => fixture.ThenOnlyTheCallerCanDisposeTheStore())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void TheProviderDisposesItsFactoryCreatedSingletonOnce(bool disposeAsync, OwnershipFixture fixture)
    {
        this.Given(_ => fixture.GivenAStoreFactory())
            .When(_ => fixture.WhenTheProviderResolvesTheStoreAndShutsDown(disposeAsync))
            .Then(_ => fixture.ThenTheProviderDisposedTheStoreOnce(disposeAsync))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void AnInstanceAndAFactoryCannotBothSupplyTheStore(bool instanceFirst, OwnershipFixture fixture)
    {
        this.Given(_ => fixture.GivenBothAnInstanceAndAFactory(instanceFirst))
            .When(_ => fixture.WhenRegisteringTheOutbox())
            .Then(_ => fixture.ThenTheSecondStoreSelectionIsRejected())
            .BDDfy();
    }

    public sealed class OwnershipFixture
    {
        private readonly ServiceCollection _services = new();
        private DisposableStore _store = null!;
        private Action<Route66OutboxOptions> _selectBoth = null!;
        private Exception? _error;

        public void GivenACallerProvidedStore()
        {
            _store = new DisposableStore();
            _services.AddRoute66(routes => routes.UseOutbox(options => options.UseStore(_store)));
        }

        public void GivenAStoreFactory() =>
            _services.AddRoute66(routes => routes.UseOutbox(options => options.UseStore(_ => new DisposableStore())));

        public async Task WhenTwoProvidersResolveTheStoreAndShutDown(bool disposeAsync)
        {
            var first = await ResolveAndReleaseAsync(disposeAsync);
            var second = await ResolveAndReleaseAsync(disposeAsync);
            first.ShouldBeSameAs(_store);
            second.ShouldBeSameAs(_store);
        }

        public async Task WhenTheProviderResolvesTheStoreAndShutsDown(bool disposeAsync) =>
            _store = await ResolveAndReleaseAsync(disposeAsync);

        private async Task<DisposableStore> ResolveAndReleaseAsync(bool disposeAsync)
        {
            var provider = _services.BuildServiceProvider(validateScopes: true);
            try
            {
                var store = provider.GetRequiredService<IOutboxStore>().ShouldBeOfType<DisposableStore>();
                provider.GetRequiredService<OutboxDispatcher>().Store.ShouldBeSameAs(store);
                return store;
            }
            finally
            {
                if (disposeAsync)
                {
                    await provider.DisposeAsync();
                }
                else
                {
                    provider.Dispose();
                }
            }
        }

        public void ThenOnlyTheCallerCanDisposeTheStore()
        {
            _store.SyncDisposals.ShouldBe(0);
            _store.AsyncDisposals.ShouldBe(0);
            _store.Dispose();
            _store.SyncDisposals.ShouldBe(1);
        }

        public void ThenTheProviderDisposedTheStoreOnce(bool disposeAsync)
        {
            _store.SyncDisposals.ShouldBe(disposeAsync ? 0 : 1);
            _store.AsyncDisposals.ShouldBe(disposeAsync ? 1 : 0);
        }

        public void GivenBothAnInstanceAndAFactory(bool instanceFirst)
        {
            var store = new InMemoryOutboxStore();
            Action<Route66OutboxOptions> instance = options => options.UseStore(store);
            Action<Route66OutboxOptions> factory = options => options.UseStore(_ => new InMemoryOutboxStore());
            _selectBoth = instanceFirst ? instance + factory : factory + instance;
        }

        public void WhenRegisteringTheOutbox() =>
            _error = Record.Exception(() => _services.AddRoute66(routes => routes.UseOutbox(_selectBoth)));

        public void ThenTheSecondStoreSelectionIsRejected() =>
            _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("Select exactly one outbox store.");
    }

    private sealed class DisposableStore : IOutboxStore, IDisposable, IAsyncDisposable
    {
        public int SyncDisposals { get; private set; }
        public int AsyncDisposals { get; private set; }

        public void Dispose() => SyncDisposals++;

        public ValueTask DisposeAsync()
        {
            AsyncDisposals++;
            return default;
        }

        public Task InitializeAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<IOutboxTransaction?> BeginAsync(string owner, string id, CancellationToken token) => throw new NotSupportedException();
        public Task<OutboxBatch?> ClaimAsync(string owner, string? id, TimeSpan leaseDuration, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> AdvanceAsync(OutboxBatch batch, int nextIndex, bool completed, CancellationToken token) => throw new NotSupportedException();
        public Task DeferAsync(OutboxBatch batch, TimeSpan delay, CancellationToken token) => throw new NotSupportedException();
        public Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token) => throw new NotSupportedException();
    }
}
