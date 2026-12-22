using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Xml.Linq;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recovery.MongoDb;
using Late4dTrain.Route66.Recovery.PostgreSql;
using Late4dTrain.Route66.Recovery.Relational;
using Late4dTrain.Route66.Recovery.SqlServer;
using Late4dTrain.Route66.Testing;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using Npgsql;
using Shouldly;
using static Late4dTrain.Route66.Recovery.Tests.RecoveryStoreTests;

namespace Late4dTrain.Route66.Recovery.Tests;

// A small visible partition follows thousands of quarantines belonging to a different endpoint.
internal sealed class EndpointPageFixture : IAsyncDisposable
{
    private const string Endpoint = "projection";
    private const int ForeignRows = 4096;
    private readonly string _source;
    private readonly string _owner;
    private readonly string _name;
    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);
    private readonly CountingStore _store;
    private readonly DbConnection? _database;
    private readonly MongoClient? _mongo;
    private BsonDocument? _find;
    private readonly List<string> _keys = [];
    private readonly List<string> _seen = [];
    private readonly Stopwatch _elapsed = new();
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromMinutes(1));
    private CancellationToken Token => _stop.Token;
    private ServiceProvider? _provider;
    private RecoveryDispatcher Worker => _provider!.GetRequiredService<RecoveryDispatcher>();
    private IMongoDatabase Mongo => _mongo!.GetDatabase("route66_tests");
    private bool PostgreSql => _database is NpgsqlConnection;
    private string Table => PostgreSql ? $"public.\"{_name}\"" : $"[dbo].[{_name}]";
    private bool _initialised;

    public EndpointPageFixture(Guid id, string? variable = null, string settings = "")
    {
        _source = $"urn:recovery:{id:N}";
        _owner = DeliveryIdentity.ConsumerKey(_source);
        _name = $"scope_{id:N}";
        switch (variable)
        {
            case "ROUTE66_POSTGRESQL_CONNECTION_STRING":
                _database = new NpgsqlConnection(settings);
                _store = new(new PostgreSqlRecoveryStore(settings, _name));
                break;
            case "ROUTE66_SQLSERVER_CONNECTION_STRING":
                _database = SqlTestDatabase.Connect();
                _store = new(new SqlServerRecoveryStore(SqlTestDatabase.Connect, _name));
                break;
            case "ROUTE66_MONGODB_CONNECTION_STRING":
                var config = MongoClientSettings.FromConnectionString(settings);
                config.ClusterConfigurator = cluster => cluster.Subscribe<CommandStartedEvent>(e =>
                {
                    if (_find is not null || e.CommandName != "find" || e.Command["find"] != _name ||
                        !e.Command.Contains("sort")) return;
                    // The driver releases its raw command buffer when the callback returns.
                    // Keep a detached copy of only the query shape needed for explain.
                    var query = new BsonDocument();
                    foreach (var field in new[] { "find", "filter", "projection", "sort", "limit", "collation" })
                        if (e.Command.TryGetValue(field, out var value)) query[field] = value;
                    _find = MongoDB.Bson.Serialization.BsonSerializer.Deserialize<BsonDocument>(query.ToBson());
                });
                _mongo = new MongoClient(config);
                _store = new(new MongoDbRecoveryStore(Mongo, _name));
                break;
            default:
                _store = new(new InMemoryRecoveryStore());
                break;
        }
    }

    private ServiceProvider Start() => Build(_store, new Clock(), new Projection(), _source, configure: policy =>
    {
        var copy = _secret.ToArray();
        policy.UseCursorSigningKey(copy);
        Array.Clear(copy);
    });

    private async Task ImportAsync(string id)
    {
        var envelope = Input(id);
        _keys.Add(SavedDelivery.KeyFor(_source, Endpoint, envelope));
        await Worker.ImportAsync(_provider!.GetRequiredService<BrokerEndpoint>(), envelope, id, envelope.Data, Token);
    }

    public async Task GivenSparseQuarantines()
    {
        await _store.InitializeAsync(Token);
        _initialised = true;
        _provider = Start();
        foreach (var key in new[] { "first", "second", "third" }) await ImportAsync(key);
        _keys.Sort(StringComparer.Ordinal);

        if (_database is not null)
        {
            await _database.OpenAsync(Token);
            await using var seed = _database.CreateCommand();
            var rows = PostgreSql
                ? $"SELECT lpad(upper(to_hex(i)), 64, '0') FROM generate_series(1,{ForeignRows}) AS i"
                : $"SELECT TOP ({ForeignRows}) RIGHT(REPLICATE('0',64)+CONVERT(varchar,ROW_NUMBER() OVER (ORDER BY (SELECT NULL))),64) FROM sys.all_objects a CROSS JOIN sys.all_objects b";
            seed.CommandText = $@"INSERT INTO {Table} (owner_id, endpoint_id, entry_key, revision, status, available_at, document)
SELECT @owner, 'another', input.k, 'rev', 3, 0, '{{}}' FROM ({rows}) AS input(k)";
            Parameter(seed, "@owner", _owner);
            (await seed.ExecuteNonQueryAsync(Token)).ShouldBe(ForeignRows);
            seed.CommandText = PostgreSql ? $"ANALYZE {Table}" : $"UPDATE STATISTICS {Table} WITH FULLSCAN";
            seed.Parameters.Clear();
            await seed.ExecuteNonQueryAsync(Token);
        }
        else if (_mongo is not null)
        {
            var rows = Enumerable.Range(1, ForeignRows).Select(i => new BsonDocument
            {
                ["_id"] = new BsonBinaryData(System.Text.Encoding.UTF8.GetBytes($"64:{_owner}{i:X64}")),
                ["owner"] = _owner,
                ["endpoint"] = "another",
                ["key"] = i.ToString("X64"),
                ["status"] = 3,
                ["revision"] = "rev",
                ["available"] = 0L,
                ["document"] = "{}"
            });
            await Mongo.GetCollection<BsonDocument>(_name).InsertManyAsync(rows, cancellationToken: Token);
        }
        else
        {
            for (var i = 1; i <= ForeignRows; i++)
                (await _store.TryWriteAsync(new RecoveryRow(_owner, i.ToString("X64"), "rev", RecoveryStatus.Quarantined,
                    0, "{}", "another"), null, null, Token)).ShouldBeTrue();
        }
    }

    public async Task WhenPagingAfterRestart()
    {
        _store.TrackReads = true;
        _elapsed.Start();
        var first = await Worker.ListQuarantinePageAsync(Endpoint, limit: 1, token: Token);
        _seen.Add(first.Items.ShouldHaveSingleItem().Key);
        var cursor = first.Next.ShouldNotBeNull();
        _elapsed.Stop();
        _store.TrackReads = false;

        // The anchor leaves the quarantine before the next call. Restart with the shared cursor key.
        await Worker.ResumeEndpointAsync(Endpoint, "operator", _seen[0], first.Items[0].Revision, "repair", "fixed", Token);
        await _provider!.DisposeAsync();
        _provider = Start();
        await ImportAsync("new");
        _keys.Sort(StringComparer.Ordinal);
        _store.TrackReads = true;
        (await Worker.PreviewEndpointAsync(Endpoint, 1.ToString("X64"), Token)).ShouldBeNull();
        _store.ReadKeys.Count.ShouldBe(1);
        _elapsed.Start();
        do
        {
            var page = await Worker.ListQuarantinePageAsync(Endpoint, cursor, 1, Token);
            _seen.AddRange(page.Items.Select(item => item.Key));
            cursor = page.Next;
        } while (cursor is not null && _seen.Count <= _keys.Count);
        _elapsed.Stop();
    }

    public void ThenOnlyMatchingRowsWereRead()
    {
        _seen.ShouldBe(_keys.Where(key => string.CompareOrdinal(key, _seen[0]) >= 0));
        _store.ReadKeys.ShouldBe(_seen);
        _store.Queries.ShouldBe(_seen.Count + 1);
        _store.PeakPage.ShouldBe(1);
        _store.Scanned.ShouldBe(_seen.Count);
        _elapsed.Elapsed.ShouldBeLessThan(TimeSpan.FromMinutes(1));
    }

    public async Task AndAStalePageCannotHideLaterWork()
    {
        _store.Stale = true;
        var stale = await Worker.ListQuarantinePageAsync(Endpoint, limit: 1, token: Token);
        stale.Items.ShouldBeEmpty();
        _store.Stale = false;
        var page = await Worker.ListQuarantinePageAsync(Endpoint, stale.Next.ShouldNotBeNull(), 1, Token);
        page.Items.ShouldHaveSingleItem().Key.ShouldBe(_keys.Where(key => key != _seen[0]).Skip(1).First());
        var queries = _store.Queries;
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            Worker.ListQuarantinePageAsync(Endpoint, token: new CancellationToken(true)));
        _store.Queries.ShouldBe(queries);
    }

    public async Task AndMalformedKeysCannotBlockTheNextValidPage()
    {
        foreach (var key in new[] { "0", new string('!', 64), new string('0', 63) + "a" })
            (await _store.TryWriteAsync(new RecoveryRow(_owner, key, "rev", RecoveryStatus.Quarantined,
                0, "{}", Endpoint), null, null, Token)).ShouldBeTrue();
        var page = await Worker.ListQuarantinePageAsync(Endpoint, limit: 1, token: Token);
        page.Items.ShouldHaveSingleItem().Key.ShouldBe(_keys.First(key => key != _seen[0]));
    }

    public async Task AndEndpointMatchesAreExactBeforeLimitingReadingOrWriting()
    {
        var key = new string('0', 64);
        var padded = new RecoveryRow(_owner, key, "rev", RecoveryStatus.Quarantined, 0, "{}", Endpoint + " ");
        (await _store.TryWriteAsync(padded, null, null, Token)).ShouldBeTrue();
        var page = await _store.ScanQuarantinedAsync(_owner, Endpoint, null, 1, Token);
        page.ShouldHaveSingleItem().Key.ShouldBe(_keys.First(item => item != _seen[0]));
        (await _store.FindEndpointAsync(_owner, Endpoint, key, "rev", Token)).ShouldBeNull();
        var replacement = new RecoveryRow(_owner, key, "changed", RecoveryStatus.Pending, 0, "{}", Endpoint);
        (await _store.TryWriteAsync(replacement, "rev", null, Token)).ShouldBeFalse();
    }

    public async Task AndAPhysicalDuplicateCannotShadowAValidMongoKey()
    {
        if (_mongo is null) return;
        var rows = Mongo.GetCollection<BsonDocument>(_name);
        var key = _keys.First(item => item != _seen[0]);
        var duplicate = await rows.Find(Builders<BsonDocument>.Filter.Eq("key", key)).SingleAsync(Token);
        duplicate["_id"] = new BsonBinaryData(new byte[] { 1 });
        var error = await Assert.ThrowsAsync<MongoWriteException>(() => rows.InsertOneAsync(duplicate, cancellationToken: Token));
        error.WriteError.Category.ShouldBe(ServerErrorCategory.DuplicateKey);
    }

    private static void Parameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = value is int ? DbType.Int32 : DbType.String;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    public async Task AndTheQueryUsedTheScopeIndex()
    {
        if (_mongo is not null)
        {
            var query = _find.ShouldNotBeNull();
            var explain = await Mongo.RunCommandAsync<BsonDocument>(new BsonDocument
            {
                ["explain"] = query,
                ["verbosity"] = "executionStats"
            }, cancellationToken: Token);
            var stats = explain["executionStats"];
            explain["queryPlanner"]["winningPlan"].ToString()!.ShouldContain("recovery_scope");
            stats["totalDocsExamined"].ToInt64().ShouldBeLessThanOrEqualTo(1);
            return;
        }

        await using var command = _database!.CreateCommand();
        if (!PostgreSql)
        {
            command.CommandText = "SET STATISTICS XML ON";
            await command.ExecuteNonQueryAsync(Token);
        }
        command.CommandText = PostgreSql
            ? "EXPLAIN (ANALYZE, COSTS OFF) " + RecoveryPageSql.PostgreSql(Table)
            : RecoveryPageSql.SqlServer(Table);
        Parameter(command, "@owner", _owner);
        Parameter(command, "@endpoint", Endpoint);
        Parameter(command, "@after", "");
        Parameter(command, "@count", 1);
        await using var reader = await command.ExecuteReaderAsync(Token);
        if (PostgreSql)
        {
            var lines = new List<string>();
            while (await reader.ReadAsync(Token)) lines.Add(reader.GetString(0));
            lines.Any(line => line.Contains(_name + "_scope", StringComparison.Ordinal)).ShouldBeTrue();
        }
        else
        {
            (await reader.NextResultAsync(Token)).ShouldBeTrue();
            (await reader.ReadAsync(Token)).ShouldBeTrue();
            var plan = XDocument.Parse(reader.GetString(0));
            plan.Descendants().Any(node => node.Attribute("PhysicalOp")?.Value == "Index Seek" &&
                node.Descendants().Any(item => item.Attribute("Index")?.Value == $"[{_name}_scope]")).ShouldBeTrue();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_provider is not null) await _provider.DisposeAsync();
        if (_database is not null)
        {
            await using var database = _database;
            if (_initialised && database.State == ConnectionState.Open)
            {
                await using var cleanup = database.CreateCommand();
                cleanup.CommandText = $"DROP TABLE {Table}";
                await cleanup.ExecuteNonQueryAsync();
            }
        }
        if (_mongo is not null)
        {
            using var client = _mongo;
            if (_initialised) await Mongo.DropCollectionAsync(_name);
        }
        _stop.Dispose();
    }

    private sealed class CountingStore(IRecoveryStore inner) : IRecoveryStore, IRecoveryEndpointQuery
    {
        public bool IsDurable => true;
        public int Queries { get; private set; }
        public int PeakPage { get; private set; }
        public int Scanned { get; private set; }
        public List<string> ReadKeys { get; } = [];
        public bool Stale { get; set; }
        public bool TrackReads { get; set; }

        public async Task<IReadOnlyList<RecoveryIndex>> ScanQuarantinedAsync(string owner, string endpointId,
            string? after, int limit, CancellationToken token)
        {
            Queries++;
            var page = await ((IRecoveryEndpointQuery)inner).ScanQuarantinedAsync(owner, endpointId, after, limit, token);
            PeakPage = Math.Max(PeakPage, page.Count);
            Scanned += page.Count;
            return page;
        }

        public Task InitializeAsync(CancellationToken token) => inner.InitializeAsync(token);
        public Task<RecoveryRow?> FindAsync(string owner, string key, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected unscoped read.");
        public async Task<RecoveryRow?> FindEndpointAsync(string owner, string endpointId, string key, string? revision,
            CancellationToken token)
        {
            var row = await ((IRecoveryEndpointQuery)inner).FindEndpointAsync(owner, endpointId, key, revision, token);
            if (TrackReads && row is not null)
            {
                revision.ShouldNotBeNullOrEmpty();
                ReadKeys.Add(key);
            }
            return Stale && row is not null
                ? new RecoveryRow(owner, key, "changed", row.Status, row.AvailableAt, row.Document, row.EndpointId) : row;
        }
        public Task<bool> TryWriteAsync(RecoveryRow row, string? expected, long? cutoff, CancellationToken token) =>
            inner.TryWriteAsync(row, expected, cutoff, token);
        public Task<IReadOnlyList<RecoveryIndex>> ScanAsync(string owner, RecoveryScan scan, long now, string? after,
            int limit, CancellationToken token) => throw new InvalidOperationException("Unexpected owner-wide scan.");
        public Task<bool> TryPurgeAsync(string owner, string key, string revision, long now, CancellationToken token) =>
            inner.TryPurgeAsync(owner, key, revision, now, token);
    }
}
