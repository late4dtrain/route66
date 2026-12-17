using AutoFixture.Xunit2;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using TestStack.BDDfy;
using static Late4dTrain.Route66.Sagas.Tests.Fixtures.SagaRegistrationFixture;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaRegistrationLifetimeTests
{
    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void ReplacingTheSelectedStoreBeforeRegistrationCompletesIsRejected(bool removeFirst, Guid id)
    {
        using var scenario = new Scenario();
        this.Given(_ => scenario.GivenASeparateKeyedStore(id))
            .When(_ => scenario.WhenReplacingTheStoreInTheSameCall(removeFirst))
            .Then(_ => scenario.ThenTheChangeIsRejected())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false, false)]
    [InlineAutoData(false, true)]
    [InlineAutoData(true, false)]
    [InlineAutoData(true, true)]
    public void LaterRegistrationsCannotChangeTheSagaStore(bool direct, bool replace, Guid id)
    {
        using var scenario = new Scenario();
        this.Given(_ => scenario.GivenASagaStoreAndAMapping(direct, id))
            .When(_ => scenario.WhenAnotherCallChangesTheStore(replace))
            .Then(_ => scenario.ThenTheChangeIsRejected())
            .And(_ => scenario.ThenTheOriginalProviderKeepsItsStore())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void ACompletedMappingCannotChangeTheStorageIdentity(bool early, Guid id)
    {
        using var scenario = new Scenario();
        this.Given(_ => scenario.GivenARegistration(early, id))
            .When(_ => scenario.WhenTryingToChangeTheName())
            .Then(_ => scenario.ThenTheMappingStaysFixed(id))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(true, "3", "00:00:10")]
    [InlineAutoData(false, "3", "00:00:10")]
    [InlineAutoData(true, "0", "00:00:00")]
    [InlineAutoData(false, "0", "00:00:00")]
    public void ACodeOverrideSurvivesAMappingOnlyContribution(bool mappingFirst, string history, string interval, Guid id)
    {
        using var scenario = new Scenario();
        this.Given(_ => scenario.GivenConfiguredDefaults(history, interval))
            .When(_ => scenario.WhenAddingTwoContributions(mappingFirst, id))
            .Then(_ => scenario.ThenTheOverrideApplies())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData("0", 0)]
    [InlineAutoData("-1", -1)]
    public void AHistorySizeLeftInvalidAfterMergingIsRejected(string history, int expected, Guid id)
    {
        using var scenario = new Scenario();
        this.Given(_ => scenario.GivenConfiguredDefaults(history, "00:00:10"))
            .When(_ => scenario.WhenAddingWithoutAnOverride(id))
            .Then(_ => scenario.ThenTheInvalidHistoryIsRejected(expected))
            .BDDfy();
    }

    private sealed class Scenario : IDisposable
    {
        private readonly ServiceCollection _services = new();
        private SagaRegistration<TableSaga, TableState> _mapping = null!;
        private IConfiguration _config = null!;
        private ServiceProvider _provider = null!;
        private Exception? _failure;
        private readonly InMemorySagaStateStore _original = new();

        public void GivenASeparateKeyedStore(Guid id) =>
            _services.AddKeyedSingleton<ISagaStateStore>(id, new InMemorySagaStateStore());

        public void WhenReplacingTheStoreInTheSameCall(bool removeFirst) =>
            _failure = Record.Exception(() => _services.AddRoute66(routes => routes.UseSagas(s =>
            {
                s.UseStore(_original);
                if (removeFirst)
                {
                    routes.Services.RemoveAll<ISagaStateStore>();
                    s.UseInMemoryStore();
                }
                else
                {
                    routes.Services.Replace(ServiceDescriptor.Singleton<ISagaStateStore>(new InMemorySagaStateStore()));
                }
            })));

        public void GivenASagaStoreAndAMapping(bool direct, Guid id)
        {
            if (direct)
            {
                _services.AddSingleton<ISagaStateStore>(_original);
            }
            else
            {
                _services.AddRoute66(r => r.UseSagas(s => s.UseStore(_original)));
            }
            _services.AddRoute66(r => r.UseSagas(s => s.Add<TableSaga, TableState>()
                .Named(id.ToString()).StartsWith<GuestSeated>(m => m.TableNumber)));
            _provider = _services.BuildServiceProvider(validateScopes: true);
        }

        public void WhenAnotherCallChangesTheStore(bool replace) =>
            _failure = Record.Exception(() => _services.AddRoute66(routes =>
            {
                if (replace)
                {
                    routes.Services.Replace(ServiceDescriptor.Singleton<ISagaStateStore>(new InMemorySagaStateStore()));
                }
                else
                {
                    routes.Services.AddSingleton<ISagaStateStore>(new InMemorySagaStateStore());
                }
            }));

        public void ThenTheChangeIsRejected() => _failure.ShouldBeOfType<InvalidOperationException>();

        public void ThenTheOriginalProviderKeepsItsStore() =>
            _provider.GetRequiredService<ISagaStateStore>().ShouldBeSameAs(_original);

        public void GivenARegistration(bool early, Guid id)
        {
            _services.AddRoute66(r => r.UseSagas(s =>
            {
                s.UseInMemoryStore();
                _mapping = s.Add<TableSaga, TableState>().Named(id.ToString()).StartsWith<GuestSeated>(m => m.TableNumber);
            }));
            _provider = _services.BuildServiceProvider();
            if (early)
            {
                _provider.GetRequiredService<SagaSettings>();
            }
        }

        public void WhenTryingToChangeTheName() => _failure = Record.Exception(() => _mapping.Named("different"));

        public void ThenTheMappingStaysFixed(Guid id)
        {
            _failure.ShouldBeOfType<InvalidOperationException>();
            _provider.GetRequiredService<SagaSettings>().SagaNames.ShouldHaveSingleItem().ShouldBe(id.ToString());
            _provider.GetRequiredService<SagaDefinition<TableSaga, TableState>>().Name.ShouldBe(id.ToString());
        }

        public void GivenConfiguredDefaults(string history, string interval) =>
            _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sagas:HandledMessageIdsToKeep"] = history,
                ["Sagas:UnsentMessageResendInterval"] = interval
            }).Build();

        public void WhenAddingTwoContributions(bool mappingFirst, Guid id)
        {
            _services.AddRoute66(_config, routes =>
            {
                void Map() => routes.UseSagas(s => s.Add<TableSaga, TableState>()
                    .Named(id.ToString()).StartsWith<GuestSeated>(m => m.TableNumber));
                if (mappingFirst)
                {
                    Map();
                }
                routes.UseSagas(s =>
                {
                    s.UseInMemoryStore();
                    s.HandledMessageIdsToKeep = 4;
                    s.UnsentMessageResendInterval = TimeSpan.FromSeconds(12);
                });
                if (!mappingFirst)
                {
                    Map();
                }
            });
            _provider = _services.BuildServiceProvider();
        }

        public void WhenAddingWithoutAnOverride(Guid id) =>
            _failure = Record.Exception(() =>
            {
                _services.AddRoute66(_config, routes =>
                {
                    routes.UseSagas(s => s.UseInMemoryStore());
                    routes.UseSagas(s => s.Add<TableSaga, TableState>()
                        .Named(id.ToString()).StartsWith<GuestSeated>(m => m.TableNumber));
                });
            });

        public void ThenTheInvalidHistoryIsRejected(int expected)
        {
            var error = _failure.ShouldBeOfType<ArgumentOutOfRangeException>();
            error.ParamName.ShouldBe(nameof(Route66SagaOptions.HandledMessageIdsToKeep));
            error.ActualValue.ShouldBe(expected);
        }

        public void ThenTheOverrideApplies()
        {
            _provider.GetRequiredService<SagaSettings>().HandledMessageIdsToKeep.ShouldBe(4);
            _provider.GetRequiredService<SagaUnsentMessageResender>().ResendAfter.ShouldBe(TimeSpan.FromSeconds(12));
        }

        public void Dispose() => _provider?.Dispose();
    }
}
