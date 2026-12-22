using AutoFixture.Xunit2;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Recovery.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Recovery.Tests;

public class SqlServerFactoryTests
{
    [Theory]
    [AutoData]
    public void RegistrationDefersTheFactoryAndCreatesAConnectionForEachOperation(Scenario scenario)
    {
        this.Given(_ => scenario.GivenARegisteredStore())
            .When(_ => scenario.WhenTwoOperationsEncounterAFactoryFailure())
            .Then(_ => scenario.ThenEachOperationRequestedItsOwnConnection())
            .BDDfy();
    }

    [Fact]
    public async Task InvalidFactoriesAndTableNamesFailBeforeOpeningAnyConnection()
    {
        Assert.Throws<ArgumentNullException>(() => new SqlServerRecoveryStore((Func<SqlConnection>)null!));
        Assert.Throws<ArgumentException>(() => new SqlServerRecoveryStore(() => throw new IOException(), "invalid]table"));
        var store = new SqlServerRecoveryStore(() => null!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.InitializeAsync(default));
    }

    public sealed class Scenario
    {
        private int _calls;
        private ServiceProvider _services = null!;

        public void GivenARegisteredStore()
        {
            var services = new ServiceCollection();
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:route66:sql-factory");
                routes.UseRecovery(recovery => recovery.UseSqlServerStore(() =>
                {
                    _calls++;
                    throw new IOException();
                }));
            });
            _services = services.BuildServiceProvider();
        }

        public async Task WhenTwoOperationsEncounterAFactoryFailure()
        {
            await using var services = _services;
            var store = services.GetRequiredService<IRecoveryStore>();
            store.ShouldBeOfType<SqlServerRecoveryStore>();
            _calls.ShouldBe(0);
            await Assert.ThrowsAsync<IOException>(() => store.InitializeAsync(default));
            await Assert.ThrowsAsync<IOException>(() => store.FindAsync("owner", "key", default));
        }

        public void ThenEachOperationRequestedItsOwnConnection() => _calls.ShouldBe(2);
    }
}
