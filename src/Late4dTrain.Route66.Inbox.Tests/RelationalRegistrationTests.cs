using System.Data.Common;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Outbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Inbox.Tests;

public abstract class RelationalRegistrationTests
{
    protected abstract void Register(Route66Builder routes, bool useOutbox, Func<IServiceProvider, DbConnection>? factory,
        string? explicitConnection);

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void BindingTheStoreDoesNotRequireAnOpenDatabase(bool useOutbox, string name)
    {
        using var scenario = new Scenario(useOutbox, Register);
        this.Given(_ => scenario.GivenProviderSettings(name))
            .When(_ => scenario.WhenRegisteringTheConfiguredStore())
            .Then(_ => scenario.ThenTheStoreSupportsReadOnlyLookup())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void TheProviderRejectsUnknownStoreSettingsWithoutPrintingValues(bool useOutbox, string value)
    {
        using var scenario = new Scenario(useOutbox, Register);
        this.Given(_ => scenario.GivenASetting("TableNme", value))
            .When(_ => scenario.WhenRegisteringTheConfiguredStore())
            .Then(_ => scenario.ThenOnlyTheSettingPathIsReported(value))
            .BDDfy();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyReservationDomainsAreRejectedDuringBinding(bool useOutbox)
    {
        using var scenario = new Scenario(useOutbox, Register);
        this.Given(_ => scenario.GivenASetting("ReservationDomain", "  "))
            .When(_ => scenario.WhenRegisteringTheConfiguredStore())
            .Then(_ => scenario.ThenTheDomainIsRejected())
            .BDDfy();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheProviderRejectsNamesThatWouldTruncateTheIndex(bool useOutbox)
    {
        using var scenario = new Scenario(useOutbox, Register);
        this.Given(_ => scenario.GivenASetting("TableName", new string('x', 120)))
            .When(_ => scenario.WhenRegisteringTheConfiguredStore())
            .Then(_ => scenario.ThenTheTableNameIsRejected())
            .BDDfy();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConnectionsAreRequestedOnlyOnFirstUseAndOwnedByTheStore(bool useOutbox)
    {
        using var scenario = new Scenario(useOutbox, Register);
        this.Given(_ => scenario.GivenAFactoryWithAnIncompatibleDriver())
            .When(_ => scenario.WhenInitializingTheStore())
            .Then(_ => scenario.ThenTheConnectionIsDisposedWithoutOpeningIt())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void AFactoryIgnoresTheConfiguredConnection(bool useOutbox, Guid invalidConnection)
    {
        using var scenario = new Scenario(useOutbox, Register);
        this.Given(_ => scenario.GivenASetting("ConnectionString", invalidConnection.ToString()))
            .And(_ => scenario.GivenAFactoryForTheConfiguredStore())
            .When(_ => scenario.WhenInitializingTheStore())
            .Then(_ => scenario.ThenTheConnectionIsDisposedWithoutOpeningIt())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void AFactoryConflictsWithAnExplicitConnectionDuringRegistration(bool useOutbox, string name)
    {
        using var scenario = new Scenario(useOutbox, Register);
        this.Given(_ => scenario.GivenProviderSettings(name))
            .When(_ => scenario.WhenRegisteringAFactoryWithAnExplicitConnection())
            .Then(_ => scenario.ThenOnlyTheSettingPathIsReported(name))
            .And(_ => scenario.ThenTheFactoryHasNotRun())
            .BDDfy();
    }

    private sealed class Scenario(bool useOutbox, Action<Route66Builder, bool, Func<IServiceProvider, DbConnection>?, string?> register)
        : IDisposable
    {
        private readonly ServiceCollection _services = new();
        private IConfiguration _configuration = null!;
        private ServiceProvider? _provider;
        private Func<Task>? _initialize;
        private string _path = null!;
        private Exception? _error;
        private int _created;
        private int _disposed;

        public void GivenProviderSettings(string name)
        {
            var settings = new DbConnectionStringBuilder { ["Application Name"] = name };
            GivenASetting("ConnectionString", settings.ConnectionString);
        }

        public void ThenTheStoreSupportsReadOnlyLookup()
        {
            _error.ShouldBeNull();
            ResolveStore();
        }

        private void ResolveStore()
        {
            _provider = _services.BuildServiceProvider(validateScopes: true);
            if (useOutbox)
            {
                var store = _provider.GetRequiredService<IOutboxStore>();
                store.ShouldBeAssignableTo<IOutboxReceiptLookup>();
                _initialize = () => store.InitializeAsync(default);
            }
            else
            {
                var store = _provider.GetRequiredService<IInboxStore>();
                store.ShouldBeAssignableTo<IInboxReceiptLookup>();
                _initialize = () => store.InitializeAsync(default);
            }

            _created.ShouldBe(0);
        }

        public void GivenASetting(string name, string value)
        {
            _path = $"Route66:{(useOutbox ? "Outbox" : "Inbox")}:Store:{name}";
            _configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [_path] = value
            }).Build();
        }

        public void WhenRegisteringTheConfiguredStore() =>
            _error = Record.Exception(() => _services.AddRoute66(_configuration.GetSection("Route66"),
                routes => register(routes, useOutbox, null, null)));

        public void WhenRegisteringAFactoryWithAnExplicitConnection() =>
            _error = Record.Exception(() => _services.AddRoute66(_configuration.GetSection("Route66"),
                routes => register(routes, useOutbox, CreateConnection, _configuration[_path])));

        public void ThenTheFactoryHasNotRun() => _created.ShouldBe(0);

        public void ThenOnlyTheSettingPathIsReported(string value)
        {
            _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain(_path);
            _error!.ToString().ShouldNotContain(value);
        }

        public void ThenTheDomainIsRejected() =>
            _error.ShouldBeOfType<ArgumentException>().Message.ShouldContain("ReservationDomain");

        public void ThenTheTableNameIsRejected() =>
            _error.ShouldBeOfType<ArgumentException>().Message.ShouldContain("TableName");

        private DbConnection CreateConnection(IServiceProvider provider)
        {
            provider.ShouldNotBeNull();
            _created++;
            return new UnexpectedConnection(() => _disposed++);
        }

        public void GivenAFactoryWithAnIncompatibleDriver()
        {
            _services.AddRoute66(routes => register(routes, useOutbox, CreateConnection, null));
            ResolveStore();
        }

        public void GivenAFactoryForTheConfiguredStore()
        {
            _services.AddRoute66(_configuration.GetSection("Route66"),
                routes => register(routes, useOutbox, CreateConnection, null));
            ResolveStore();
        }

        public async Task WhenInitializingTheStore() => _error = await Record.ExceptionAsync(_initialize!);

        public void ThenTheConnectionIsDisposedWithoutOpeningIt()
        {
            _error.ShouldBeOfType<InvalidOperationException>();
            _created.ShouldBe(1);
            _disposed.ShouldBe(1);
        }

        public void Dispose() => _provider?.Dispose();
    }

    private sealed class UnexpectedConnection(Action disposed) : DbConnection
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => string.Empty;
        public override string DataSource => string.Empty;
        public override string ServerVersion => string.Empty;
        public override System.Data.ConnectionState State => System.Data.ConnectionState.Closed;
        public override void Open() => throw new NotSupportedException();
        public override void Close() { }
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel level) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();

        public override ValueTask DisposeAsync()
        {
            disposed();
            return ValueTask.CompletedTask;
        }
    }
}
