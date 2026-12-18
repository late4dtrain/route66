using Late4dTrain.Route66.Inbox.PostgreSql;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.Outbox.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using RabbitMQ.Client;

internal sealed partial class Worker
{
    private static readonly string[] Queues = ["board", "mail", "audit"];

    private async Task StaleReaderAsync(bool attach, CancellationToken token)
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(_broker) }.CreateConnectionAsync(token);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
        var queue = _prefix + "_stale";
        if (attach)
        {
            await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, cancellationToken: token);
            await channel.QueueBindAsync(queue, _prefix, "", cancellationToken: token);
        }
        else
        {
            await channel.QueueDeleteAsync(queue, ifUnused: true, ifEmpty: true, cancellationToken: token);
        }
    }

    private async Task SetupAsync(bool restore, CancellationToken token)
    {
        await using var admin = new NpgsqlConnection(_admin);
        await admin.OpenAsync(token);
        // Only hex run identifiers and fixed suffixes become database names.
        async Task CreateAsync(string target, string template)
        {
            await using var create = new NpgsqlCommand($"CREATE DATABASE {target} TEMPLATE {template}", admin);
            await create.ExecuteNonQueryAsync(token);
        }
        if (restore)
        {
            if (_prefix != _run + "_restored") throw new InvalidOperationException();
            await CreateAsync(_run + "_snapshot", _run + "_live");
            await CreateAsync(_prefix, _run + "_snapshot");
        }
        else
        {
            await CreateAsync(_prefix, "template0");
            await using var db = new NpgsqlConnection(_database);
            await db.OpenAsync(token);
            await using var schema = new NpgsqlCommand("""
                CREATE TABLE orders(position int PRIMARY KEY, message_id text UNIQUE NOT NULL);
                CREATE TABLE effects(endpoint text NOT NULL, position int NOT NULL, message_id text NOT NULL,
                    handler text NOT NULL, channel text, PRIMARY KEY(endpoint,position), UNIQUE(endpoint,message_id));
                """, db);
            await schema.ExecuteNonQueryAsync(token);
            await new PostgreSqlOutboxStore(new PostgreSqlOutboxStoreOptions { ConnectionString = _database })
                .InitializeAsync(token);
            await new PostgreSqlInboxStore(new PostgreSqlInboxStoreOptions { ConnectionString = _database })
                .InitializeAsync(token);
        }
        await using var connection = await new ConnectionFactory { Uri = new Uri(_broker) }.CreateConnectionAsync(token);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
        await channel.ExchangeDeclareAsync(_prefix, ExchangeType.Fanout, durable: true, autoDelete: false, cancellationToken: token);
        foreach (var suffix in Queues)
        {
            var queue = _prefix + "_" + suffix;
            await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
                arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }, cancellationToken: token);
            await channel.QueueBindAsync(queue, _prefix, "", cancellationToken: token);
        }
    }

    private async Task<object> InspectAsync(CancellationToken token)
    {
        await using var db = new NpgsqlConnection(_database);
        await db.OpenAsync(token);
        var effects = new List<object>();
        await using var query = new NpgsqlCommand("""
            SELECT endpoint, position, message_id, handler, channel FROM effects ORDER BY position, endpoint;
            SELECT count(*), count(*) FILTER (WHERE next_index=1 AND completed_at_ms IS NOT NULL AND payload IS NULL
                                              AND lease_id IS NULL),
                count(*) FILTER (WHERE next_index=0 AND completed_at_ms IS NULL AND payload IS NOT NULL),
                count(*) FILTER (WHERE lease_id IS NOT NULL) FROM route66_outbox;
            SELECT count(*) FROM route66_inbox;
            SELECT position, message_id FROM orders ORDER BY position;
            """, db);
        var keys = new List<(string Owner, string Receipt)>();
        var orders = new List<string>();
        long rows, complete, pending, leases;
        await using (var result = await query.ExecuteReaderAsync(token))
        {
            while (await result.ReadAsync(token))
            {
                var endpoint = result.GetString(0);
                var id = result.GetString(2);
                keys.Add((DeliveryIdentity.ConsumerKey("urn:drill:" + endpoint),
                    DeliveryIdentity.ForBroker(Producer, id, endpoint).StorageKey));
                effects.Add(new
                {
                    endpoint, position = result.GetInt32(1), message = Digest(id), handler = result.GetString(3),
                    channel = result.IsDBNull(4) ? null : result.GetString(4)
                });
            }
            await result.NextResultAsync(token);
            await result.ReadAsync(token);
            (rows, complete, pending, leases) = (result.GetInt64(0), result.GetInt64(1), result.GetInt64(2), result.GetInt64(3));
            await result.NextResultAsync(token);
            await result.ReadAsync(token);
            if (result.GetInt64(0) != effects.Count) throw new InvalidOperationException();
            await result.NextResultAsync(token);
            while (await result.ReadAsync(token))
            {
                if (orders.Count + 1 != result.GetInt32(0)) throw new InvalidOperationException();
                orders.Add(Digest(result.GetString(1)));
            }
        }
        // A row count alone cannot establish that each original operation can still be recovered by key.
        await using var provider = Publisher(false);
        var producer = provider.GetRequiredService<IProducerOutbox>();
        for (var index = 0; index < orders.Count; ++index)
        {
            var key = "order-" + (index + 1);
            var operation = await producer.FindAsync(key, key, token);
            if (operation is null || Digest(operation.MessageIds.Single()) != orders[index])
                throw new InvalidOperationException();
        }
        foreach (var pair in keys)
        {
            await using var receipt = new NpgsqlCommand("""
                SELECT 1 FROM route66_inbox WHERE owner_id=$1 AND receipt_id=$2 AND completed_at_ms IS NOT NULL
                """, db);
            receipt.Parameters.AddWithValue(pair.Owner);
            receipt.Parameters.AddWithValue(pair.Receipt);
            if (await receipt.ExecuteScalarAsync(token) is null) throw new InvalidOperationException();
        }

        await using var connection = await new ConnectionFactory { Uri = new Uri(_broker) }.CreateConnectionAsync(token);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
        var depths = new Dictionary<string, uint>();
        foreach (var suffix in Queues)
        {
            var state = await channel.QueueDeclarePassiveAsync(_prefix + "_" + suffix, token);
            if (state.ConsumerCount != 0) throw new InvalidOperationException();
            depths[suffix] = state.MessageCount;
        }
        var published = new List<object>();
        for (var i = 0; i < depths["audit"]; i++)
        {
            var item = await channel.BasicGetAsync(_prefix + "_audit", autoAck: true, cancellationToken: token)
                ?? throw new InvalidOperationException();
            published.Add(new { message = Digest(item.BasicProperties.MessageId!), wire = item.BasicProperties.Type });
        }
        return new { orders, effects, rows, complete, pending, leases, depths, published };
    }
}
