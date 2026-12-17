using AutoFixture.Xunit2;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Inbox.MongoDb;
using Late4dTrain.Route66.Inbox.PostgreSql;
using Late4dTrain.Route66.Inbox.SqlServer;
using Late4dTrain.Route66.Outbox.MongoDb;
using Late4dTrain.Route66.Outbox.PostgreSql;
using Late4dTrain.Route66.Outbox.SqlServer;
using Microsoft.Data.SqlClient;
using MongoDB.Driver;
using Npgsql;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Inbox.Tests;

public class ReservationDomainTests
{
    [Theory]
    [AutoData]
    public void ReservationsAreSharedOnlyForTheSameProviderAndResource(Guid id)
    {
        var scenario = new Scenario();
        this.Given(_ => scenario.GivenTwoProvidersAndTwoTables())
            .When(_ => scenario.WhenCheckingReservations(id))
            .Then(_ => scenario.ThenOnlyTheSameTableIsBlocked())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData("dbo", "ROUTE66_INBOX", "dbo", "route66_inbox")]
    [InlineAutoData("a.b", "c", "a", "b.c")]
    public void EquivalentSqlServerLocksCannotReenter(string schema, string table, string otherSchema, string otherTable, Guid id)
    {
        var scenario = new Scenario();
        this.Given(_ => scenario.GivenSqlServerLocks(schema, table, otherSchema, otherTable))
            .When(_ => scenario.WhenCheckingReservations(id))
            .Then(_ => scenario.ThenAllAreBlocked())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void SqlStoresCompareTheDatabaseAcrossBothFeatures(bool postgres, Guid id)
    {
        var scenario = new Scenario();
        this.Given(_ => scenario.GivenDirectConnections(postgres))
            .When(_ => scenario.WhenCheckingReservations(id))
            .Then(_ => scenario.ThenOnlyTheSameTableIsBlocked())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData("orders", "ORDERS", 5432)]
    [InlineAutoData("127.0.0.1", "127.0.0.1", 15432)]
    [InlineAutoData("[::1]", "::1", 15432)]
    public void PostgreSqlUsesTheEffectivePortAcrossBothFeatures(string inlineHost, string host, int port, Guid id)
    {
        var scenario = new Scenario();
        this.Given(_ => scenario.GivenInlineAndSeparatePorts(inlineHost, host, port))
            .When(_ => scenario.WhenCheckingReservations(id))
            .Then(_ => scenario.ThenOnlyTheSameTableIsBlocked())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void MongoStoresCompareTheClusterAndCollectionAcrossBothFeatures(Guid id)
    {
        using var first = new MongoClient(new MongoClientSettings { Server = new MongoServerAddress("localhost", 31001) });
        using var second = new MongoClient(new MongoClientSettings { Server = new MongoServerAddress("localhost", 31002) });
        var scenario = new Scenario();
        this.Given(_ => scenario.GivenTwoClusters(first, second))
            .When(_ => scenario.WhenCheckingReservations(id))
            .Then(_ => scenario.ThenOnlyTheSameTableIsBlocked())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void UnidentifiedFactoriesCannotBypassTheGuard(bool reverse, Guid id)
    {
        var scenario = new Scenario();
        this.Given(_ => scenario.GivenAnOpaqueFactoryAndAConfiguredStore(reverse))
            .When(_ => scenario.WhenCheckingReservations(id))
            .Then(_ => scenario.ThenAllAreBlocked())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AnOpaqueStoreOnlyConflictsWithTheActiveOwnerAndId(Guid id)
    {
        var scenario = new Scenario();
        this.Given(_ => scenario.GivenAResourceAndAnOpaqueStore())
            .When(_ => scenario.WhenCheckingBeforeAndAfterRelease(id))
            .Then(_ => scenario.ThenOnlyTheActiveReservationIsBlocked())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ASharedDomainUnifiesAliasesButAllowsAnIndependentFactory(Guid id)
    {
        var scenario = new Scenario();
        this.Given(_ => scenario.GivenTwoAliasesAndIndependentFactories())
            .When(_ => scenario.WhenCheckingReservations(id))
            .Then(_ => scenario.ThenOnlyTheSameTableIsBlocked())
            .BDDfy();
    }

    private sealed class Scenario
    {
        private Exception?[] _errors = null!;
        private object _original = null!;
        private object[] _nested = null!;

        public void GivenAnOpaqueFactoryAndAConfiguredStore(bool reverse)
        {
            var unknown = new PostgreSqlInboxStore(() => throw new NotSupportedException()).ReservationDomain;
            var configured = new PostgreSqlInboxStore(new PostgreSqlInboxStoreOptions
            {
                ConnectionString = new NpgsqlConnectionStringBuilder { Host = "orders", Database = "shop" }.ConnectionString
            }).ReservationDomain;

            _original = reverse ? configured : unknown;
            _nested = new[] { reverse ? unknown : configured };
        }

        public void GivenAResourceAndAnOpaqueStore()
        {
            _original = DeliveryReservation.ForResource("orders", "west");
            _nested = new[] { DeliveryReservation.DomainFor(new object()) };
        }

        public void WhenCheckingBeforeAndAfterRelease(Guid id)
        {
            Exception? Check(string owner, string key) =>
                Record.Exception(() => DeliveryReservation.CheckAvailable(_nested[0], owner, key));

            var key = id.ToString();
            ExecutionContext inherited;
            using (new DeliveryReservation(_original, "owner", key))
            {
                inherited = ExecutionContext.Capture()!;
                _errors = new[] { Check("owner", key), Check("other", key), Check("owner", key + "-child"), null };
            }

            ExecutionContext.Run(inherited, _ => _errors[3] = Check("owner", key), null);
        }

        public void ThenOnlyTheActiveReservationIsBlocked()
        {
            _errors[0].ShouldBeOfType<InvalidOperationException>();
            _errors.Skip(1).ShouldAllBe(error => error == null);
        }

        public void GivenTwoAliasesAndIndependentFactories()
        {
            object Connection(string host) => new SqlServerInboxStore(new SqlServerInboxStoreOptions
            {
                ConnectionString = new SqlConnectionStringBuilder { DataSource = host, InitialCatalog = "orders" }.ConnectionString,
                ReservationDomain = "primary"
            }).ReservationDomain;

            object Factory(string name) => new SqlServerInboxStore(() => throw new NotSupportedException(),
                new SqlServerInboxStoreOptions { ReservationDomain = name }).ReservationDomain;

            _original = Connection("west");
            _nested = new[] { Connection("west-alias"), Factory("secondary"), Factory("archive") };
        }

        public void GivenInlineAndSeparatePorts(string inlineHost, string host, int port)
        {
            const string table = "shared";
            _original = new PostgreSqlOutboxStore(new PostgreSqlOutboxStoreOptions
            {
                TableName = table,
                ConnectionString = new NpgsqlConnectionStringBuilder { Host = $"{inlineHost}:{port}", Database = "orders" }.ConnectionString
            }).ReservationDomain;

            object Inbox(int explicitPort, string database) => new PostgreSqlInboxStore(new PostgreSqlInboxStoreOptions
            {
                TableName = table,
                ConnectionString = new NpgsqlConnectionStringBuilder { Host = host, Port = explicitPort, Database = database }.ConnectionString
            }).ReservationDomain;

            _nested = new[] { Inbox(port, "orders"), Inbox(port + 1, "orders"), Inbox(port, "stock") };
        }

        public void GivenDirectConnections(bool postgres)
        {
            object Domain(bool outbox, string host, string database, string app)
            {
                const string table = "shared";
                if (postgres)
                {
                    var value = new NpgsqlConnectionStringBuilder { Host = host, Database = database, ApplicationName = app }.ConnectionString;
                    return outbox
                        ? new PostgreSqlOutboxStore(new PostgreSqlOutboxStoreOptions { TableName = table, ConnectionString = value }).ReservationDomain
                        : new PostgreSqlInboxStore(new PostgreSqlInboxStoreOptions { TableName = table, ConnectionString = value }).ReservationDomain;
                }

                var sql = new SqlConnectionStringBuilder { DataSource = host, InitialCatalog = database, ApplicationName = app }.ConnectionString;
                return outbox
                    ? new SqlServerOutboxStore(new SqlServerOutboxStoreOptions { TableName = table, ConnectionString = sql }).ReservationDomain
                    : new SqlServerInboxStore(new SqlServerInboxStoreOptions { TableName = table, ConnectionString = sql }).ReservationDomain;
            }

            _original = Domain(true, "first", "orders", "writer");
            _nested = new[]
            {
                Domain(false, "FIRST", "orders", "reader"),
                Domain(true, "second", "orders", "writer"),
                Domain(true, "first", "stock", "writer")
            };
        }

        public void GivenTwoClusters(IMongoClient first, IMongoClient second)
        {
            using var parent = new MongoDbOutboxStore(first.GetDatabase("orders"), "shared");
            using var child = new MongoDbInboxStore(first.GetDatabase("orders"), "shared");
            using var other = new MongoDbOutboxStore(second.GetDatabase("orders"), "shared");
            using var stock = new MongoDbOutboxStore(first.GetDatabase("stock"), "shared");
            _original = parent.ReservationDomain;
            _nested = new[] { child.ReservationDomain, other.ReservationDomain, stock.ReservationDomain };
        }

        public void GivenSqlServerLocks(string schema, string table, string otherSchema, string otherTable)
        {
            _original = new SqlServerInboxStore(() => throw new NotSupportedException(),
                new SqlServerInboxStoreOptions { Schema = schema, TableName = table }).ReservationDomain;
            _nested = new[]
            {
                new SqlServerInboxStore(() => throw new NotSupportedException(),
                    new SqlServerInboxStoreOptions { Schema = otherSchema, TableName = otherTable }).ReservationDomain,
                new SqlServerOutboxStore(() => throw new NotSupportedException(),
                    new SqlServerOutboxStoreOptions { Schema = otherSchema, TableName = otherTable }).ReservationDomain
            };
        }

        public void WhenCheckingReservations(Guid id)
        {
            using var ancestor = new DeliveryReservation(_original, "owner", id.ToString());
            _errors = _nested.Select(domain => Record.Exception(() =>
                DeliveryReservation.CheckAvailable(domain, "owner", id.ToString()))).ToArray();
        }

        public void ThenAllAreBlocked()
        {
            foreach (var error in _errors)
            {
                error.ShouldBeOfType<InvalidOperationException>();
            }
        }

        public void GivenTwoProvidersAndTwoTables()
        {
            _original = new SqlServerInboxStore(() => throw new NotSupportedException()).ReservationDomain;
            _nested = new[]
            {
                new SqlServerInboxStore(() => throw new NotSupportedException()).ReservationDomain,
                new SqlServerInboxStore(() => throw new NotSupportedException(), new SqlServerInboxStoreOptions { TableName = "other" }).ReservationDomain,
                new PostgreSqlInboxStore(() => throw new NotSupportedException()).ReservationDomain
            };
        }

        public void ThenOnlyTheSameTableIsBlocked()
        {
            _errors[0].ShouldBeOfType<InvalidOperationException>();
            _errors[1].ShouldBeNull();
            _errors[2].ShouldBeNull();
        }
    }
}
