using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Inbox;
using Late4dTrain.Route66.Inbox.PostgreSql;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.Outbox.PostgreSql;
using Late4dTrain.Route66.RabbitMq;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using RabbitMQ.Client;

// One operation per process. Only synthetic counters and identity hashes go back to the controller.
try
{
    var worker = new Worker(args[1], args[2]);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    var result = await worker.RunAsync(args[0], args[3..], deadline.Token);
    Console.WriteLine(JsonSerializer.Serialize(result));
    return 0;
}
catch (Exception error)
{
    // Driver messages can contain connection information.
    Console.Error.WriteLine(error.GetType().Name);
    return 1;
}

#if V2
[MessageType("drill.placed.v2")]
internal sealed record Placed(int Position, string? Channel = null) : IEvent;
#else
[MessageType("drill.placed.v1")]
internal sealed record Placed(int Position) : IEvent;
#endif

internal sealed partial class Worker
{
    private const string Producer = "urn:drill:producer";
    private readonly string _database;
    private readonly string _admin;
    private readonly string _prefix;
    private readonly string _broker;
    private readonly string _run;
    private static string Digest(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    public Worker(string run, string copy)
    {
        if (!Guid.TryParseExact(run, "N", out _) || copy is not ("live" or "restored"))
            throw new ArgumentException();
        _run = "r66_" + run;
        _prefix = _run + "_" + copy;
        _broker = Environment.GetEnvironmentVariable("ROUTE66_RABBITMQ_CONNECTION_STRING")!;
        var uri = new Uri(_broker);
        var settings = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("ROUTE66_POSTGRESQL_CONNECTION_STRING")!);
        if (settings.Host != "127.0.0.1" || uri.Scheme != "amqp" || uri.Host != "127.0.0.1" ||
            uri.Port < 1 || uri.Query != string.Empty || settings.Port < 1)
            throw new InvalidOperationException();
        // Database snapshots must have no connections, even from idle connection pools.
        settings.Pooling = false;
        _admin = settings.ConnectionString;
        settings.Database = _prefix;
        _database = settings.ConnectionString;
    }

    public async Task<object> RunAsync(string action, string[] parameters, CancellationToken token)
    {
        switch (action)
        {
            case "stage": return await StageAsync(int.Parse(parameters[0]), token);
            case "dispatch": return await DispatchAsync(parameters[0] == "crash", token);
            case "consume": return await ConsumeAsync(parameters[0], parameters[1], int.Parse(parameters[2]), token);
            case "inspect": return await InspectAsync(token);
            case "setup": await SetupAsync(false, token); break;
            case "restore": await SetupAsync(true, token); break;
            case "attach": await StaleReaderAsync(true, token); break;
            case "detach": await StaleReaderAsync(false, token); break;
            default: throw new ArgumentException();
        }
        return new { ready = true };
    }

    private ServiceProvider Publisher(bool crash)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri(Producer);
            routes.UseRabbitMq(_broker, mq => mq.Publish<Placed>().RequireRoute().To(_prefix));
            routes.UseOutbox(options =>
            {
                options.ProducerOnly = true;
                options.LeaseDuration = TimeSpan.FromSeconds(2);
                options.BatchSize = 1;
                var store = new PostgreSqlOutboxStore(new PostgreSqlOutboxStoreOptions { ConnectionString = _database });
                options.UseStore(crash ? new ExitBeforeCheckpoint(store) : (IOutboxStore)store);
#if V2
                options.MapSavedEvent<Placed>("drill.placed.v1",
                    old => new Placed(old.GetProperty("Position").GetInt32(), "converted"));
#endif
            });
        });
        return services.BuildServiceProvider(validateScopes: true);
    }

    private async Task<object> StageAsync(int position, CancellationToken token)
    {
        await using var provider = Publisher(false);
        await using var db = new NpgsqlConnection(_database);
        await db.OpenAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        var order = "order-" + position;
        var result = await provider.GetRequiredService<IProducerOutbox>().StageAsync(tx, order, order,
            (writer, ct) =>
            {
                using var scope = MessageScope.BeginEvent(new EventMetadata(streamKey: "orders", sequence: position));
#if V2
                return writer.PublishAsync(new Placed(position, "native"), ct);
#else
                return writer.PublishAsync(new Placed(position), ct);
#endif
            }, token);
        if (result.Status != ProducerStatus.Staged) throw new InvalidOperationException();
        var message = result.MessageIds.Single();
        await using var insert = new NpgsqlCommand("INSERT INTO orders VALUES ($1,$2)", db, tx);
        insert.Parameters.AddWithValue(position);
        insert.Parameters.AddWithValue(message);
        await insert.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return new { message = Digest(message) };
    }

    private async Task<object> DispatchAsync(bool crash, CancellationToken token)
    {
        await using var provider = Publisher(crash);
        var dispatcher = provider.GetRequiredService<OutboxDispatcher>();
        while (await dispatcher.DrainAsync(token) == 0) await Task.Delay(100, token);
        return new { claimed = 1 };
    }

    private async Task<object> ConsumeAsync(string endpoint, string mode, int copies, CancellationToken token)
    {
        if (endpoint is not ("board" or "mail" or "stale")) throw new ArgumentException();
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:drill:" + endpoint);
#if V2
            routes.EventContract<Placed>(endpoint, contract => contract.Alias("drill.placed.v1"));
#endif
            routes.UseRabbitMq(_broker, mq =>
            {
                mq.StrictReplies = new() { DenyAll = true };
                if (mode == "unreadable") mq.Serializer = new RejectOldBody();
                mq.Receive<Placed>().Endpoint(endpoint).WithHandler<Projection>().RequireHandler()
                    .From(_prefix + "_" + endpoint);
            });
            routes.UseInbox(options =>
            {
                var store = new PostgreSqlInboxStore(new PostgreSqlInboxStoreOptions { ConnectionString = _database });
                options.UseStore(new InboxFault(store, mode));
            });
        });
        await using var app = services.BuildServiceProvider(validateScopes: true);
        var loop = app.GetRequiredService<RabbitMqReceiveLoop>();
        var meter = app.GetRequiredService<Route66Metrics>().Meter;
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledgements = 0;
        var rejections = 0;
        var skipped = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter == meter && instrument.Name is "route66.settlements" or "route66.skipped_messages")
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, count, tags, _) =>
        {
            if (instrument.Name == "route66.skipped_messages")
            {
                Interlocked.Increment(ref skipped);
                return;
            }
            string? op = null, outcome = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "route66.settlement.operation") op = tag.Value as string;
                if (tag.Key == "route66.settlement.outcome") outcome = tag.Value as string;
            }
            if (outcome != "succeeded" || op is not ("ack" or "reject"))
                settled.TrySetException(new InvalidOperationException());
            else if (op == "ack") Interlocked.Increment(ref acknowledgements);
            else Interlocked.Increment(ref rejections);
            if (acknowledgements + rejections == copies) settled.TrySetResult();
        });
        listener.Start();
        await loop.StartAsync(token);
        if (mode == "waiting") Console.WriteLine("ready");
        await settled.Task.WaitAsync(token);
        await loop.StopAsync(token);
        return new { acknowledgements, rejections, skipped };
    }

    private sealed class Projection(IInboxSession session) : IEventHandler<Placed>
    {
        public async Task HandleAsync(IMessageContext<Placed> context, CancellationToken token)
        {
            var metadata = ((IMessageMetadataContext)context).Metadata;
            if (metadata.Source != Producer || metadata.Event.StreamKey != "orders" ||
                metadata.Event.Sequence != context.Message.Position) throw new InvalidOperationException();
            await using var effect = session.Connection.CreateCommand();
            effect.Transaction = session.Transaction;
            effect.CommandText = """
                INSERT INTO effects(endpoint, position, message_id, handler, channel)
                VALUES (@endpoint, @position, @id, @handler, @channel)
                """;
            effect.Parameters.Add(new NpgsqlParameter("endpoint", metadata.Endpoint!));
            effect.Parameters.Add(new NpgsqlParameter("position", context.Message.Position));
            effect.Parameters.Add(new NpgsqlParameter("id", context.MessageId));
#if V2
            effect.Parameters.Add(new NpgsqlParameter("handler", "v2"));
            effect.Parameters.Add(new NpgsqlParameter("channel", (object?)context.Message.Channel ?? DBNull.Value));
#else
            effect.Parameters.Add(new NpgsqlParameter("handler", "v1"));
            effect.Parameters.Add(new NpgsqlParameter("channel", DBNull.Value));
#endif
            await effect.ExecuteNonQueryAsync(token);
        }
    }

    private sealed class RejectOldBody : IMessageSerializer
    {
        public string ContentType => "application/json";
        public Task<object> DeserializeAsync(ReadOnlyMemory<byte> data, Type type, CancellationToken token) =>
            throw new InvalidOperationException();
        public Task<string> SerializeAsync<T>(T value, CancellationToken token) => throw new NotSupportedException();
    }
}
