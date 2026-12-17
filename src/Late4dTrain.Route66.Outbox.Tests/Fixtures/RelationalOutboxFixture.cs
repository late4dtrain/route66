using System.Data.Common;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox.PostgreSql;
using Late4dTrain.Route66.Outbox.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Late4dTrain.Route66.Outbox.Tests.Fixtures;

internal sealed class RelationalOutboxFixture : IAsyncDisposable
{
    public const string SqlServer = "ROUTE66_SQLSERVER_CONNECTION_STRING";
    public const string PostgreSql = "ROUTE66_POSTGRESQL_CONNECTION_STRING";

    private readonly Func<DbConnection> _connect;
    private readonly NpgsqlDataSource? _postgres;
    private readonly Action<Route66OutboxOptions> _register;
    private readonly Func<IOutboxStore> _createStore;
    private readonly string _table = $"route66_orders_{Guid.NewGuid():N}";
    private readonly Uri _source = new($"https://example.org/orders/{Guid.NewGuid():N}");
    private bool _created;

    public RelationalOutboxFixture(string variable)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        Skip.If(string.IsNullOrWhiteSpace(value), $"Set {variable} to run this outbox integration test.");
        if (variable == PostgreSql)
        {
            // Share a real pool between this scenario's replicas without inheriting sockets
            // from previous test cases or leaving them open after the scenario ends.
            _postgres = NpgsqlDataSource.Create(value!);
            _connect = _postgres.CreateConnection;
            _register = options => options.UsePostgreSqlStore(_connect).EnsureCreated();
            _createStore = () => new PostgreSqlOutboxStore(_connect);
        }
        else
        {
            _connect = () => new SqlConnection(value);
            _register = options => options.UseSqlServerStore(_connect).EnsureCreated();
            _createStore = () => new SqlServerOutboxStore(_connect);
        }
    }

    public MessageMetadata Incoming { get; } = new(Guid.NewGuid().ToString("N"), "conversation", null);
    public Exception? HandlerFailure { get; set; }
    public bool FailPublication { get; set; }
    public int HandlerCalls { get; private set; }
    public List<Reservation> Reservations { get; } = new();
    public List<Publication> Publications { get; } = new();

    public IOutboxStore NewStore() => _createStore();

    public async Task CreateOrdersAsync()
    {
        await ExecuteAsync($"CREATE TABLE {_table} (order_id integer NOT NULL)");
        _created = true;
    }

    public ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton(this);
        services.AddRoute66(routes =>
        {
            routes.Source = _source;
            routes.UseDirect(direct =>
            {
                direct.Receive<PlaceOrder>().WithHandler<OrderHandler>();
                direct.Receive<ReserveStock>().WithHandler<StockHandler>();
                direct.Receive<OrderPlaced>().WithHandler<PublicationHandler>();
            });
            routes.UseOutbox(options =>
            {
                options.For<PlaceOrder>();
                _register(options);
                options.RetryDelay = TimeSpan.FromMilliseconds(1);
            });
        });

        return services.BuildServiceProvider(validateScopes: true);
    }

    public async Task DeliverAsync(IServiceProvider provider)
    {
        using var scope = MessageScope.BeginSendingAs(Incoming);
        await provider.GetRequiredService<ICommandRouter>().SendAsync(new PlaceOrder(42));
    }

    public async Task<int> OrderCountAsync() =>
        Convert.ToInt32(await ExecuteAsync($"SELECT COUNT(*) FROM {_table} WHERE order_id = 42"));

    // The observer reads on a separate connection so it only sees committed business data.
    private async Task<object?> ExecuteAsync(string sql)
    {
        await using var connection = _connect();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await using var postgres = _postgres;
        if (_created)
        {
            await ExecuteAsync($"DROP TABLE {_table}");
        }
    }

    public sealed record PlaceOrder(int OrderId) : ICommand;
    public sealed record ReserveStock(int OrderId) : ICommand;
    public sealed record OrderPlaced(int OrderId) : IEvent;
    public sealed record Reservation(int OrderId, int CommittedOrders);
    public sealed record Publication(int OrderId, string MessageId, string CorrelationId, string? CausationId);

    private sealed class OrderHandler(IOutboxSession session, IEventRouter events, RelationalOutboxFixture fixture)
        : ICommandHandler<PlaceOrder>
    {
        public async Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken cancellationToken)
        {
            fixture.HandlerCalls++;
            await using var insert = session.Connection.CreateCommand();
            insert.Transaction = session.Transaction;
            insert.CommandText = $"INSERT INTO {fixture._table} (order_id) VALUES (@id)";
            var parameter = insert.CreateParameter();
            parameter.ParameterName = "@id";
            parameter.Value = context.Message.OrderId;
            insert.Parameters.Add(parameter);
            await insert.ExecuteNonQueryAsync(cancellationToken);

            await context.SendAsync(new ReserveStock(context.Message.OrderId), cancellationToken);
            await events.PublishAsync(new OrderPlaced(context.Message.OrderId), cancellationToken);
            if (fixture.HandlerFailure is not null)
            {
                throw fixture.HandlerFailure;
            }
        }
    }

    private sealed class StockHandler(RelationalOutboxFixture fixture) : ICommandHandler<ReserveStock>
    {
        public async Task HandleAsync(IMessageContext<ReserveStock> context, CancellationToken cancellationToken)
        {
            fixture.Reservations.Add(new Reservation(context.Message.OrderId, await fixture.OrderCountAsync()));
        }
    }

    private sealed class PublicationHandler(RelationalOutboxFixture fixture) : IEventHandler<OrderPlaced>
    {
        public Task HandleAsync(IMessageContext<OrderPlaced> context, CancellationToken cancellationToken)
        {
            fixture.Publications.Add(new Publication(context.Message.OrderId, context.MessageId,
                context.CorrelationId, context.CausationId));
            if (fixture.FailPublication)
            {
                throw new IOException("Publication failed after commit.");
            }

            return Task.CompletedTask;
        }
    }
}
