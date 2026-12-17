using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Inbox.Tests.Fixtures;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Inbox.Tests;

[Trait("Category", "Integration")]
public class PostgreSqlNestedDeliveryTests
{
    // Keep pooled socket I/O on the thread pool through BDDfy steps and asynchronous cleanup.
    [SkippableTheory]
    [InlineAutoData(true, false)]
    [InlineAutoData(false, true)]
    [InlineAutoData(true, true)]
    [InlineAutoData(false, false)]
    public Task ASharedReceiptCannotWaitOnItsOwnCaller(bool outerOutbox, bool innerOutbox, Guid id) =>
        Task.Run(async () =>
        {
            await using var scenario = new Scenario(id, outerOutbox, innerOutbox, shared: true);
            this.Given(_ => scenario.GivenTwoDirectRouters())
                .When(_ => scenario.WhenTheNestedSendReusesTheParentId())
                .Then(_ => scenario.ThenTheChildIsRejectedBeforeOpeningAConnection())
                .And(_ => scenario.ThenTheParentReceiptAndEnlistedWriteRollBack())
                .And(_ => scenario.ThenRetryingWithAFreshChildIdCommitsBothWrites())
                .BDDfy();
        });

    [SkippableTheory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public Task SeparateReservationDomainsAllowTheSameNestedDelivery(bool outbox, Guid id) =>
        Task.Run(async () =>
        {
            await using var scenario = new Scenario(id, outbox, outbox, shared: false);
            this.Given(_ => scenario.GivenTwoDirectRouters())
                .When(_ => scenario.WhenTheNestedSendReusesTheParentId())
                .Then(_ => scenario.ThenEachNamespaceCommitsTheSameId())
                .BDDfy();
        });

    [SkippableTheory]
    [AutoData]
    public Task AnInlineAndAnExplicitPortCannotBypassTheGuard(Guid id) =>
        Task.Run(async () =>
        {
            const string variable = RelationalInboxFixture.PostgreSql;
            var value = Environment.GetEnvironmentVariable(variable);
            Skip.If(string.IsNullOrWhiteSpace(value), $"Set {variable} to run this PostgreSQL integration test.");
            await using var scenario = new PortScenario(value!, id.ToString("N"));
            this.Given(_ => scenario.GivenTwoRoutersAddressingTheSameEndpoint())
                .When(_ => scenario.WhenTheChildReusesTheId())
                .Then(_ => scenario.ThenOnlyTheParentRan())
                .And(_ => scenario.ThenTheChildCanCommitAfterRollback())
                .BDDfy();
        });

    private sealed record Submit : ICommand;

    private sealed class PortScenario(string connection, string id) : ICommandHandler<Submit>, IAsyncDisposable
    {
        private readonly string _table = $"r66_{id}";
        private ServiceProvider? _parent;
        private ServiceProvider? _child;
        private Exception? _failure;
        private int _calls;

        public async Task GivenTwoRoutersAddressingTheSameEndpoint()
        {
            var settings = new NpgsqlConnectionStringBuilder(connection);
            await using (var endpoint = new NpgsqlConnection(connection))
            {
                await endpoint.OpenAsync();
                Skip.If(!endpoint.DataSource.StartsWith("tcp://", StringComparison.Ordinal), "Inline ports require a TCP endpoint.");
                settings.Host = endpoint.Host;
                settings.Port = endpoint.Port;
                settings.Database = endpoint.Database;
            }

            _parent = BuildProvider(settings.ConnectionString);
            var host = settings.Host!.Contains(':') ? $"[{settings.Host.Trim('[', ']')}]" : settings.Host;
            settings.Host = $"{host}:{settings.Port}";
            settings.Remove("Port");
            _child = BuildProvider(settings.ConnectionString);
            await _parent.GetRequiredService<IInboxStore>().InitializeAsync(default);
        }

        private ServiceProvider BuildProvider(string value)
        {
            var services = new ServiceCollection();
            services.AddSingleton<ICommandHandler<Submit>>(this);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri($"urn:orders:{id}");
                routes.UseDirect(d => d.Send<Submit>());
                routes.UseInbox(i => i.UsePostgreSqlStore(value, store => store.TableName = _table));
            });
            return services.BuildServiceProvider(validateScopes: true);
        }

        private async Task SendAsync(IServiceProvider provider, CancellationToken token)
        {
            using var sending = MessageScope.BeginSendingAs(new MessageMetadata(id, "order", null));
            await provider.GetRequiredService<IRoute66Router>().SendAsync(new Submit(), token);
        }

        public Task HandleAsync(IMessageContext<Submit> context, CancellationToken token) =>
            ++_calls == 1 ? SendAsync(_child!, token) : Task.CompletedTask;

        public async Task WhenTheChildReusesTheId()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            _failure = await Record.ExceptionAsync(() => SendAsync(_parent!, deadline.Token));
        }

        public void ThenOnlyTheParentRan()
        {
            _failure.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("reserved by its caller");
            _calls.ShouldBe(1);
        }

        public async Task ThenTheChildCanCommitAfterRollback()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await SendAsync(_child!, deadline.Token);
            _calls.ShouldBe(2);
            await SendAsync(_parent!, deadline.Token);
            _calls.ShouldBe(2);
        }

        public async ValueTask DisposeAsync()
        {
            await using var parent = _parent;
            await using var child = _child;
            if (_parent is not null)
            {
                await using var cleanup = new NpgsqlConnection(connection);
                await cleanup.OpenAsync();
                await using var drop = new NpgsqlCommand($"DROP TABLE IF EXISTS public.{_table}", cleanup);
                await drop.ExecuteNonQueryAsync();
            }
        }
    }

    private sealed class Scenario : IAsyncDisposable
    {
        private readonly Receiver _outer;
        private readonly Receiver _inner;
        private readonly string _id;
        private readonly bool _shared;
        private Exception? _failure;

        public Scenario(Guid id, bool outerOutbox, bool innerOutbox, bool shared)
        {
            const string variable = RelationalInboxFixture.PostgreSql;
            var value = Environment.GetEnvironmentVariable(variable);
            Skip.If(string.IsNullOrWhiteSpace(value), $"Set {variable} to run this PostgreSQL integration test.");
            _id = id.ToString("N");
            _shared = shared;
            var schema = shared ? "public" : "pg_temp";
            var table = $"r66_{_id}";
            var source = new Uri($"urn:orders:{_id}");
            _outer = new Receiver(value!, source, outerOutbox, schema, table, shared ? null : "warehouse");
            _inner = new Receiver(value!, source, innerOutbox, schema, table, shared ? null : "billing");
            _outer.Child = _inner.Router;
        }

        public async Task GivenTwoDirectRouters()
        {
            // The Outbox schema can also hold a plain Inbox receipt. Create it first on shared tables.
            if (_inner.Outbox)
            {
                await _inner.InitializeAsync();
                await _outer.InitializeAsync();
            }
            else
            {
                await _outer.InitializeAsync();
                await _inner.InitializeAsync();
            }

            if (!_shared)
            {
                // Both stores address pg_temp.<table> but PostgreSQL resolves it in separate physical namespaces.
                var first = await _outer.ScalarAsync("SELECT pg_my_temp_schema()::bigint");
                var second = await _inner.ScalarAsync("SELECT pg_my_temp_schema()::bigint");
                first.ShouldNotBe(0);
                second.ShouldNotBe(0);
                first.ShouldNotBe(second);
            }
        }

        public async Task WhenTheNestedSendReusesTheParentId() =>
            _failure = await Record.ExceptionAsync(SendAsync);

        private async Task SendAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var sending = MessageScope.BeginSendingAs(new MessageMetadata(_id, "order", null));
            await _outer.Router.SendAsync(new Submit(), deadline.Token);
        }

        public void ThenTheChildIsRejectedBeforeOpeningAConnection()
        {
            _failure.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("reserved by its caller");
            _outer.Ids.ShouldHaveSingleItem().ShouldBe(_id);
            _inner.Opens.ShouldBe(0);
            _inner.Ids.ShouldBeEmpty();
        }

        public async Task ThenTheParentReceiptAndEnlistedWriteRollBack()
        {
            (await _outer.ScalarAsync($"SELECT count(*) FROM {_outer.Table}")).ShouldBe(0);
            (await _outer.WritesAsync()).ShouldBe(0);
        }

        public async Task ThenRetryingWithAFreshChildIdCommitsBothWrites()
        {
            _outer.ReuseId = false;
            await SendAsync();
            _outer.Ids.ShouldBe(new[] { _id, _id });
            _inner.Ids.ShouldHaveSingleItem().ShouldNotBe(_id);
            (await _outer.CommittedAsync()).ShouldBe(2);
            (await _outer.WritesAsync()).ShouldBe(1);
            (await _inner.WritesAsync()).ShouldBe(1);
        }

        public async Task ThenEachNamespaceCommitsTheSameId()
        {
            _failure.ShouldBeNull();
            foreach (var receiver in new[] { _outer, _inner })
            {
                receiver.Ids.ShouldHaveSingleItem().ShouldBe(_id);
                (await receiver.CommittedAsync()).ShouldBe(1);
                (await receiver.WritesAsync()).ShouldBe(1);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await using var outer = _outer;
            await using var inner = _inner;
            if (_shared)
            {
                await _outer.ExecuteAsync($"DROP TABLE IF EXISTS {_outer.Table}");
            }
        }
    }

    private sealed class Receiver : IAsyncDisposable
    {
        private readonly NpgsqlDataSource _pool;
        private readonly ServiceProvider _services;
        public IRoute66Router Router => _services.GetRequiredService<IRoute66Router>();
        public IRoute66Router? Child { get; set; }
        public bool ReuseId { get; set; } = true;
        public List<string> Ids { get; } = new();
        public int Opens { get; private set; }
        public bool Outbox { get; }
        public string Table { get; }

        public Receiver(string connection, Uri source, bool outbox, string schema, string table, string? domain)
        {
            Outbox = outbox;
            Table = $"{schema}.{table}";
            // Retain the temporary tables on one dedicated connection. Disposing this pool ends the session.
            _pool = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connection)
            {
                Pooling = true,
                Multiplexing = false,
                MinPoolSize = 0,
                MaxPoolSize = 1,
                NoResetOnClose = true,
                Timeout = 3
            });
            var services = new ServiceCollection();
            services.AddSingleton(this);
            services.AddTransient<ICommandHandler<Submit>, Handler>();
            services.AddRoute66(routes =>
            {
                routes.Source = source;
                routes.UseDirect(d => d.Send<Submit>());
                if (outbox)
                {
                    routes.UseOutbox(o => o.UsePostgreSqlStore(Open, settings =>
                    {
                        settings.Schema = schema;
                        settings.TableName = table;
                        settings.ReservationDomain = domain;
                    }));
                }
                else
                {
                    routes.UseInbox(i => i.UsePostgreSqlStore(Open, settings =>
                    {
                        settings.Schema = schema;
                        settings.TableName = table;
                        settings.ReservationDomain = domain;
                    }));
                }
            });
            _services = services.BuildServiceProvider(validateScopes: true);
        }

        private NpgsqlConnection Open()
        {
            Opens++;
            return _pool.CreateConnection();
        }

        public async Task InitializeAsync()
        {
            await ExecuteAsync("CREATE TEMP TABLE writes (id text PRIMARY KEY)");
            if (Outbox)
            {
                await _services.GetRequiredService<IOutboxStore>().InitializeAsync(default);
            }
            else
            {
                await _services.GetRequiredService<IInboxStore>().InitializeAsync(default);
            }
            Opens = 0;
        }

        public Task<long> WritesAsync() => ScalarAsync("SELECT count(*) FROM pg_temp.writes");
        public Task<long> CommittedAsync() => ScalarAsync($"SELECT count(*) FROM {Table} WHERE completed_at_ms IS NOT NULL");

        public async Task<long> ScalarAsync(string sql)
        {
            await using var command = _pool.CreateCommand(sql);
            return (long)(await command.ExecuteScalarAsync())!;
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var command = _pool.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            await _pool.DisposeAsync();
        }
    }

    private sealed class Handler(Receiver receiver, IServiceProvider services) : ICommandHandler<Submit>
    {
        public async Task HandleAsync(IMessageContext<Submit> context, CancellationToken token)
        {
            receiver.Ids.Add(context.MessageId);
            var inbox = services.GetService<IInboxSession>();
            var outbox = services.GetService<IOutboxSession>();
            await using var write = (inbox?.Connection ?? outbox!.Connection).CreateCommand();
            write.Transaction = inbox?.Transaction ?? outbox!.Transaction;
            write.CommandText = "INSERT INTO pg_temp.writes (id) VALUES (@id)";
            write.Parameters.Add(new NpgsqlParameter("id", context.MessageId));
            await write.ExecuteNonQueryAsync(token);

            if (receiver.Child is { } child)
            {
                using var sending = receiver.ReuseId
                    ? MessageScope.BeginSendingAs(new MessageMetadata(context.MessageId, "order", null))
                    : null;
                await child.SendAsync(new Submit(), token);
            }
        }
    }
}
