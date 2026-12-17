using AutoFixture.Xunit2;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TestStack.BDDfy;
using static Late4dTrain.Route66.Sagas.Tests.Fixtures.SagaRegistrationFixture;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaStoreOwnershipTests
{
    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void OnlyTheOwnerDisposesTheStore(bool borrowed, OwnershipFixture fixture)
    {
        this.Given(_ => fixture.GivenAStore(borrowed))
            .When(_ => fixture.WhenTwoProvidersUseTheStore())
            .Then(_ => fixture.ThenOnlyOwnedStoresWereDisposedOnce(borrowed))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void RepeatedSelectionIsRejectedAcrossAndWithinCalls(bool separateCalls, OwnershipFixture fixture)
    {
        this.Given(_ => fixture.GivenTwoSelections(separateCalls))
            .When(_ => fixture.WhenRegistering())
            .Then(_ => fixture.ThenTheConflictIsReported("one saga store"))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void ConflictingSettingsCannotSilentlyChangeTheWorker(bool history, OwnershipFixture fixture)
    {
        this.Given(_ => fixture.GivenConflictingSettings(history))
            .When(_ => fixture.WhenRegistering())
            .Then(_ => fixture.ThenTheConflictIsReported(history ? "HandledMessageIdsToKeep" : "UnsentMessageResendInterval"))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void MappingOnlyCallsShareTheSelectedStoreAndSettings(bool mappingFirst, OwnershipFixture fixture)
    {
        this.Given(_ => fixture.GivenAnIndependentMapping(mappingFirst))
            .When(_ => fixture.WhenRegistering())
            .Then(_ => fixture.ThenOneWorkerUsesTheSelectedSettings())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void InvalidFactoriesFailAtTheAppropriateBoundary(bool nullFactory, OwnershipFixture fixture)
    {
        this.Given(_ => fixture.GivenAnInvalidFactory(nullFactory))
            .When(_ => fixture.WhenRegistering())
            .Then(_ => fixture.ThenTheFaultIsReportedAtFirstUse(nullFactory))
            .BDDfy();
    }

    public sealed class OwnershipFixture
    {
        private readonly ServiceCollection _services = new();
        private readonly CountingStore _borrowed = new();
        private readonly List<CountingStore> _used = new();
        private Action _registration = null!;
        private Exception? _error;

        public void GivenAStore(bool borrowed) => _services.AddRoute66(routes => routes.UseSagas(sagas =>
        {
            if (borrowed)
            {
                sagas.UseStore(_borrowed);
            }
            else
            {
                sagas.UseStore(_ => new CountingStore());
            }
        }));

        public async Task WhenTwoProvidersUseTheStore()
        {
            using var first = _services.BuildServiceProvider();
            await using var second = _services.BuildServiceProvider();
            foreach (var provider in new[] { first, second })
            {
                var store = provider.GetRequiredService<ISagaStateStore>().ShouldBeOfType<CountingStore>();
                provider.GetRequiredService<ISagaStateStore>().ShouldBeSameAs(store);
                provider.GetRequiredService<SagaUnsentMessageResender>();
                _used.Add(store);
            }
        }

        public void ThenOnlyOwnedStoresWereDisposedOnce(bool borrowed)
        {
            if (borrowed)
            {
                _used.ShouldAllBe(store => ReferenceEquals(store, _borrowed));
                _borrowed.Disposals.ShouldBe(0);
            }
            else
            {
                _used[0].ShouldNotBeSameAs(_used[1]);
                _used.ShouldAllBe(store => store.Disposals == 1);
            }
        }

        public void GivenTwoSelections(bool separateCalls) => _registration = () =>
        {
            _services.AddRoute66(routes => routes.UseSagas(sagas =>
            {
                sagas.UseStore(_borrowed);
                if (!separateCalls)
                {
                    sagas.UseInMemoryStore();
                }
            }));
            if (separateCalls)
            {
                _services.AddRoute66(routes => routes.UseSagas(sagas => sagas.UseStore<CountingStore>()));
            }
        };

        public void GivenConflictingSettings(bool history)
        {
            _services.AddRoute66(routes => routes.UseSagas(ConfigureStore));
            _registration = () => _services.AddRoute66(routes => routes.UseSagas(sagas =>
            {
                if (history)
                {
                    sagas.HandledMessageIdsToKeep = 100;
                }
                else
                {
                    sagas.UnsentMessageResendInterval = TimeSpan.FromSeconds(30);
                }
            }));
        }

        private static void ConfigureStore(Route66SagaOptions sagas)
        {
            sagas.UseInMemoryStore();
            sagas.HandledMessageIdsToKeep = 4;
            sagas.UnsentMessageResendInterval = TimeSpan.FromSeconds(12);
        }

        public void GivenAnIndependentMapping(bool mappingFirst) => _registration = () =>
            _services.AddRoute66(routes =>
            {
                void Map(Route66SagaOptions sagas) =>
                    sagas.Add<TableSaga, TableState>().StartsWith<GuestSeated>(guest => guest.TableNumber);

                routes.UseSagas(mappingFirst ? Map : ConfigureStore);
                routes.UseSagas(mappingFirst ? ConfigureStore : Map);
            });

        public void GivenAnInvalidFactory(bool nullFactory) => _registration = () =>
            _services.AddRoute66(routes => routes.UseSagas(sagas =>
            {
                Func<IServiceProvider, ISagaStateStore>? factory = nullFactory ? null : _ => null!;
                sagas.UseStore(factory!);
            }));

        public void WhenRegistering() => _error = Record.Exception(_registration);

        public void ThenTheConflictIsReported(string setting) =>
            _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain(setting);

        public void ThenOneWorkerUsesTheSelectedSettings()
        {
            _error.ShouldBeNull();
            using var provider = _services.BuildServiceProvider();
            provider.GetServices<IHostedService>().ShouldHaveSingleItem();
            provider.GetServices<IWorkProbe>().ShouldHaveSingleItem().Kind.ShouldBe("sagas");
            provider.GetServices<IWorkerProbe>().ShouldHaveSingleItem().Interval.ShouldBe(TimeSpan.FromSeconds(12));
            provider.GetRequiredService<SagaSettings>().HandledMessageIdsToKeep.ShouldBe(4);
            provider.GetRequiredService<SagaUnsentMessageResender>().ResendAfter.ShouldBe(TimeSpan.FromSeconds(12));
        }

        public void ThenTheFaultIsReportedAtFirstUse(bool nullFactory)
        {
            if (nullFactory)
            {
                _error.ShouldBeOfType<ArgumentNullException>();
                return;
            }

            _error.ShouldBeNull();
            using var provider = _services.BuildServiceProvider();
            var error = Record.Exception(() => provider.GetRequiredService<ISagaStateStore>());
            error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("returned null");
        }
    }

    private sealed class CountingStore : InMemorySagaStateStore, IDisposable, IAsyncDisposable
    {
        public int Disposals { get; private set; }

        public void Dispose() => Disposals++;

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return default;
        }
    }
}
