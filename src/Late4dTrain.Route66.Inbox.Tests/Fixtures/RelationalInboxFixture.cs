using System.Data.Common;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Late4dTrain.Route66.Inbox.Tests.Fixtures;

internal sealed class RelationalInboxFixture : IAsyncDisposable
{
    public const string SqlServer = "ROUTE66_SQLSERVER_CONNECTION_STRING";
    public const string PostgreSql = "ROUTE66_POSTGRESQL_CONNECTION_STRING";

    private readonly string _connectionString;
    private readonly bool _postgres;
    private readonly string _table = $"route66_inbox_orders_{Guid.NewGuid():N}";
    private readonly Uri _source = new($"https://example.org/orders/{Guid.NewGuid():N}");
    private bool _created;

    public RelationalInboxFixture(string variable)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        Skip.If(string.IsNullOrWhiteSpace(value), $"Set {variable} to run this inbox integration test.");
        _connectionString = value!;
        _postgres = variable == PostgreSql;
    }

    public MessageMetadata Incoming { get; } = new(Guid.NewGuid().ToString("N"), "conversation", null);
    public int HandlerCalls { get; private set; }
    public List<int> Notifications { get; } = new();
    public Action? AfterSend { get; set; }

    public ServiceProvider BuildProvider(Uri? source = null, bool retry = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton(this);
        services.AddRoute66(routes =>
        {
            routes.Source = source ?? _source;
            routes.UseDirect(direct =>
            {
                direct.Receive<PlaceOrder>().WithHandler<OrderHandler>();
                direct.Receive<NotifyWarehouse>().WithHandler<WarehouseHandler>();
            });
            if (retry)
            {
                routes.UseRecoverability<PlaceOrder>(options =>
                {
                    options.MaxRetries = 1;
                    options.InitialDelay = TimeSpan.Zero;
                });
            }

            routes.UseInbox(options =>
            {
                options.For<PlaceOrder>();
                if (_postgres)
                {
                    options.UsePostgreSql(() => new NpgsqlConnection(_connectionString));
                }
                else
                {
                    options.UseSqlServer(() => new SqlConnection(_connectionString));
                }

                options.EnsureCreated = true;
            });
        });

        return services.BuildServiceProvider(validateScopes: true);
    }

    public async Task DeliverAsync(IServiceProvider provider, CancellationToken token = default)
    {
        using var scope = MessageScope.BeginSendingAs(Incoming);
        await provider.GetRequiredService<ICommandRouter>().SendAsync(new PlaceOrder(42), token);
    }

    public static Task<int> PurgeReceiptsAsync(IServiceProvider provider) =>
        provider.GetRequiredService<IInboxStore>().PurgeAsync(
            provider.GetRequiredService<InboxMaintenance>().Owner, TimeSpan.Zero, 10, default);

    public async Task CreateOrdersAsync()
    {
        await ExecuteAsync($"CREATE TABLE {_table} (order_id integer NOT NULL, attempt integer NOT NULL)");
        _created = true;
    }

    // Observe the committed attempts from a separate connection after the handler finishes.
    public async Task<List<int>> CommittedAttemptsAsync()
    {
        await using var connection = NewConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT attempt FROM {_table} WHERE order_id = 42 ORDER BY attempt";
        await using var reader = await command.ExecuteReaderAsync();
        var attempts = new List<int>();
        while (await reader.ReadAsync())
        {
            attempts.Add(reader.GetInt32(0));
        }

        return attempts;
    }

    private DbConnection NewConnection() =>
        _postgres ? new NpgsqlConnection(_connectionString) : new SqlConnection(_connectionString);

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = NewConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_created)
        {
            await ExecuteAsync($"DROP TABLE {_table}");
        }
    }

    public sealed record PlaceOrder(int OrderId) : ICommand;
    public sealed record NotifyWarehouse(int OrderId) : ICommand;

    private sealed class OrderHandler(IInboxSession session, RelationalInboxFixture fixture) : ICommandHandler<PlaceOrder>
    {
        public async Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken cancellationToken)
        {
            fixture.HandlerCalls++;
            await using var insert = session.Connection.CreateCommand();
            insert.Transaction = session.Transaction;
            insert.CommandText = $"INSERT INTO {fixture._table} (order_id, attempt) VALUES (@id, @attempt)";
            AddParameter(insert, "@id", context.Message.OrderId);
            AddParameter(insert, "@attempt", fixture.HandlerCalls);
            await insert.ExecuteNonQueryAsync(cancellationToken);

            await context.SendAsync(new NotifyWarehouse(context.Message.OrderId), cancellationToken);
            fixture.AfterSend?.Invoke();
        }

        private static void AddParameter(DbCommand command, string name, int value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }

    private sealed class WarehouseHandler(RelationalInboxFixture fixture) : ICommandHandler<NotifyWarehouse>
    {
        public Task HandleAsync(IMessageContext<NotifyWarehouse> context, CancellationToken cancellationToken)
        {
            fixture.Notifications.Add(context.Message.OrderId);
            return Task.CompletedTask;
        }
    }
}
