using AutoFixture.Xunit2;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Sagas.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Driver;
using Npgsql;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaProviderOptionsTests
{
    [Theory]
    [AutoData]
    public void CodeOverridesConfigurationAndOptionsAreFrozenAtRegistration(OptionsFixture fixture)
    {
        using (fixture)
        {
            this.Given(_ => fixture.GivenConfiguredStoreSettings())
                .When(_ => fixture.WhenMutatingTheOptionsAfterRegistration())
                .Then(_ => fixture.ThenTheOriginalStoreUsesTheCodeOverride())
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData("SqlServer", "TableName")]
    [InlineAutoData("PostgreSql", "TableName")]
    [InlineAutoData("MongoDb", "CollectionName")]
    [InlineAutoData("AzureTableStorage", "TableName")]
    [InlineAutoData("ConflictingFactory", "ConnectionString")]
    [InlineAutoData("Unknown", "ServerName")]
    public void InvalidSettingsFailBeforeResolvingAProvider(string provider, string key, OptionsFixture fixture)
    {
        using (fixture)
        {
            this.Given(_ => fixture.GivenInvalidSettings(provider))
                .When(_ => fixture.WhenRegisteringAnInvalidProvider())
                .Then(_ => fixture.ThenOnlyTheSettingPathIsReported(key))
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void ConnectionsAreCreatedLazilyAndDisposedOnCancellation(bool postgres, OptionsFixture fixture)
    {
        using (fixture)
        {
            this.Given(_ => fixture.GivenAFactoryThatCancelsTheOperation(postgres))
                .When(_ => fixture.WhenReadingASaga())
                .Then(_ => fixture.ThenTheConnectionIsReleased(postgres))
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public void AFailedOpenReleasesTheConnection(OptionsFixture fixture)
    {
        using (fixture)
        {
            this.Given(_ => fixture.GivenAnUnconfiguredConnection())
                .When(_ => fixture.WhenReadingASaga())
                .Then(_ => fixture.ThenOpeningFailedAndReleasedTheConnection())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public void AStoreCannotUseUnacknowledgedSagaWrites(OptionsFixture fixture)
    {
        using (fixture)
        {
            this.Given(_ => fixture.GivenABorrowedMongoDatabase(WriteConcern.Unacknowledged))
                .When(_ => fixture.WhenOpeningTheStore())
                .Then(_ => fixture.ThenUnsafeWritesAreRejected())
                .And(_ => fixture.ThenTheClientCanStillSupplyDatabases())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public void ABorrowedDatabaseKeepsItsClient(OptionsFixture fixture)
    {
        using (fixture)
        {
            this.Given(_ => fixture.GivenABorrowedMongoDatabase(WriteConcern.WMajority))
                .When(_ => fixture.WhenResolvingAndDisposingTheProvider())
                .Then(_ => fixture.ThenTheClientCanStillSupplyDatabases())
                .BDDfy();
        }
    }

    public sealed class OptionsFixture : IDisposable
    {
        private readonly ServiceCollection _services = new();
        private readonly CancellationTokenSource _source = new();
        private Action<Route66SagaOptions> _configure = null!;
        private IConfiguration _configuration = null!;
        private SqlServerSagaStoreOptions _settings = null!;
        private Exception? _error;
        private MongoClient? _client;
        private NpgsqlConnection? _postgres;
        private bool _disposed;
        private int _calls;

        public void GivenConfiguredStoreSettings()
        {
            _configuration = Settings("EnsureCreated", "true");
            _configuration["Sagas:Store:UseExactKeys"] = "true";
            _services.AddRoute66(_configuration, routes => routes.UseSagas(sagas =>
                sagas.UseSqlServerStore(settings =>
                {
                    settings.EnsureCreated.ShouldBeTrue();
                    settings.UseExactKeys.ShouldBeTrue();
                    settings.EnsureCreated = false;
                    _settings = settings;
                })));
        }

        private static IConfiguration Settings(string key, string value) =>
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Route66:Sagas:Store:ConnectionString"] = new SqlConnectionStringBuilder { ApplicationName = nameof(OptionsFixture) }.ConnectionString,
                [$"Route66:Sagas:Store:{key}"] = value
            }).Build().GetSection("Route66");

        public void WhenMutatingTheOptionsAfterRegistration()
        {
            _settings.EnsureCreated = true;
            _settings.TableName = "";
            _configuration["Sagas:Store:TableName"] = "";
        }

        public void ThenTheOriginalStoreUsesTheCodeOverride()
        {
            using var provider = _services.BuildServiceProvider();
            provider.GetRequiredService<ISagaStateStore>().ShouldBeOfType<SqlServerSagaStateStore>();
            provider.GetServices<IHostedService>().ShouldHaveSingleItem();
        }

        public void GivenInvalidSettings(string provider)
        {
            _configuration = Settings(provider == "Unknown" ? "ServerName" : "EnsureCreated", "false");
            _configure = provider switch
            {
                "SqlServer" => s => s.UseSqlServerStore(o => o.TableName = new string('a', 119)),
                "PostgreSql" => s => s.UsePostgreSqlStore(o => o.TableName = new string('é', 29)),
                "MongoDb" => s => s.UseMongoDbStore(o => o.CollectionName = "system.invalid"),
                "AzureTableStorage" => s => s.UseAzureTableStorageStore(o => o.TableName = "bad-table"),
                "ConflictingFactory" => s => s.UseSqlServerStore(() => new SqlConnection(), o => o.ConnectionString = "placeholder"),
                _ => s => s.UsePostgreSqlStore()
            };
        }

        public void WhenRegisteringAnInvalidProvider() =>
            _error = Record.Exception(() => _services.AddRoute66(_configuration, routes => routes.UseSagas(_configure)));

        public void ThenOnlyTheSettingPathIsReported(string key)
        {
            var message = _error.ShouldBeOfType<InvalidOperationException>().Message;
            message.ShouldContain("Route66:Sagas:Store:" + key);
            message.ShouldNotContain("placeholder");
        }

        public void GivenAFactoryThatCancelsTheOperation(bool postgres)
        {
            _services.AddSingleton(_source);
            _services.AddRoute66(routes => routes.UseSagas(sagas =>
            {
                if (postgres)
                {
                    sagas.UsePostgreSqlStore(provider =>
                    {
                        _calls++;
                        _postgres = new NpgsqlConnection();
                        provider.GetRequiredService<CancellationTokenSource>().Cancel();
                        return _postgres;
                    });
                }
                else
                {
                    sagas.UseSqlServerStore(provider =>
                    {
                        var connection = CreateConnection();
                        provider.GetRequiredService<CancellationTokenSource>().Cancel();
                        return connection;
                    });
                }
            }));
        }

        public void GivenAnUnconfiguredConnection() =>
            _services.AddRoute66(routes => routes.UseSagas(sagas => sagas.UseSqlServerStore(CreateConnection)));

        private SqlConnection CreateConnection()
        {
            _calls++;
            var connection = new SqlConnection();
            connection.Disposed += (_, _) => _disposed = true;
            return connection;
        }

        public async Task WhenReadingASaga()
        {
            await using var provider = _services.BuildServiceProvider(validateScopes: true);
            var store = provider.GetRequiredService<ISagaStateStore>();
            _calls.ShouldBe(0);
            _error = await Record.ExceptionAsync(() => store.FindAsync("saga", "key", _source.Token));
        }

        public void ThenTheConnectionIsReleased(bool postgres)
        {
            _error.ShouldBeAssignableTo<OperationCanceledException>();
            _calls.ShouldBe(1);
            if (postgres)
            {
                Record.Exception(() => _postgres!.Open()).ShouldBeOfType<ObjectDisposedException>();
            }
            else
            {
                _disposed.ShouldBeTrue();
            }
        }

        public void ThenOpeningFailedAndReleasedTheConnection()
        {
            _error.ShouldBeOfType<InvalidOperationException>();
            _disposed.ShouldBeTrue();
        }

        public void GivenABorrowedMongoDatabase(WriteConcern concern)
        {
            _client = new MongoClient();
            var database = _client.GetDatabase("external").WithWriteConcern(concern).WithReadPreference(ReadPreference.Secondary);
            _services.AddRoute66(routes => routes.UseSagas(sagas =>
                sagas.UseMongoDbStore(database, o => o.CollectionName = "sagas")));
        }

        public void WhenOpeningTheStore() => _error = Record.Exception(WhenResolvingAndDisposingTheProvider);

        public void ThenUnsafeWritesAreRejected() =>
            _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("acknowledged");

        public void WhenResolvingAndDisposingTheProvider()
        {
            using var provider = _services.BuildServiceProvider();
            provider.GetRequiredService<ISagaStateStore>();
        }

        public void ThenTheClientCanStillSupplyDatabases() =>
            _client!.GetDatabase("external").Client.ShouldBeSameAs(_client);

        public void Dispose()
        {
            _client?.Dispose();
            _source.Dispose();
        }
    }
}
