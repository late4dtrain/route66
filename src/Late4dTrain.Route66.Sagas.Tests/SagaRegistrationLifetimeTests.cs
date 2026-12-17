using AutoFixture.Xunit2;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;
using static Late4dTrain.Route66.Sagas.Tests.Fixtures.SagaRegistrationFixture;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaRegistrationLifetimeTests
{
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
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void ACodeOverrideSurvivesAMappingOnlyContribution(bool mappingFirst, Guid id)
    {
        using var scenario = new Scenario();
        this.Given(_ => scenario.GivenConfiguredDefaults())
            .When(_ => scenario.WhenAddingTwoContributions(mappingFirst, id))
            .Then(_ => scenario.ThenTheOverrideApplies())
            .BDDfy();
    }

    private sealed class Scenario : IDisposable
    {
        private readonly ServiceCollection _services = new();
        private SagaRegistration<TableSaga, TableState> _mapping = null!;
        private IConfiguration _config = null!;
        private ServiceProvider _provider = null!;
        private Exception? _failure;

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

        public void GivenConfiguredDefaults() =>
            _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sagas:HandledMessageIdsToKeep"] = "3"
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
                });
                if (!mappingFirst)
                {
                    Map();
                }
            });
            _provider = _services.BuildServiceProvider();
        }

        public void ThenTheOverrideApplies() => _provider.GetRequiredService<SagaSettings>().HandledMessageIdsToKeep.ShouldBe(4);

        public void Dispose() => _provider?.Dispose();
    }
}
