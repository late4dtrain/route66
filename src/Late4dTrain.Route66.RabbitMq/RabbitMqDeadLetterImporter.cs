using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using RabbitMQ.Client;

namespace Late4dTrain.Route66.RabbitMq;

/// <summary>Manually quarantine deliveries from a dedicated dead-letter queue for one logical receiver.</summary>
public sealed class RabbitMqDeadLetterImporter : IDeadLetterImporter
{
    private readonly RabbitMqConnection _connection;
    private readonly string _queue;
    private readonly string _deadLetters;
    private readonly BrokerEndpoint _endpoint;
    private readonly IBrokerRecovery _recovery;
    private readonly Route66Metrics _metrics;

    internal RabbitMqDeadLetterImporter(RabbitMqConnection connection, string queue, string deadLetterQueue,
        BrokerEndpoint endpoint, IBrokerRecovery recovery, Route66Metrics? metrics = null)
    {
        if (string.IsNullOrWhiteSpace(queue) || string.IsNullOrWhiteSpace(deadLetterQueue) || queue == deadLetterQueue)
        {
            throw new ArgumentException("A dedicated dead-letter queue and its original queue are required.");
        }
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _queue = queue;
        _deadLetters = deadLetterQueue;
        _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        _recovery = recovery ?? throw new ArgumentNullException(nameof(recovery));
        _metrics = metrics ?? Route66Metrics.Shared;
    }

    public string EndpointId => _endpoint.Id;
    IBrokerRecovery IDeadLetterImporter.Recovery => _recovery;

    /// <summary>Import at most 100 deliveries per call. Count only confirmed handoffs acknowledged by this client.</summary>
    public async Task<int> ImportAsync(int maximum, CancellationToken cancellationToken = default)
    {
        if (maximum is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(maximum));
        }

        cancellationToken.ThrowIfCancellationRequested();
        await using var channel = await _connection.CreateChannelAsync(new CreateChannelOptions(false, false), cancellationToken);
        var count = 0;
        while (count < maximum)
        {
            var item = await channel.BasicGetAsync(_deadLetters, autoAck: false, cancellationToken);
            if (item is null)
            {
                break;
            }

            await ImportOneAsync(channel, item, cancellationToken);
            count++;
        }
        return count;
    }

    internal async Task ImportOneAsync(IChannel channel, BasicGetResult item, CancellationToken cancellationToken)
    {
        var properties = item.BasicProperties;
        var envelope = RabbitMqMessageReader.TryRead(properties, item.Body, out _);
        using var telemetry = MessageProcessTelemetry.Start(_metrics, RabbitMqTelemetry.MessagingSystem, _deadLetters, null, envelope);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateOrigin(properties);
            var reference = Reference(properties.MessageId, item.Body);
            await _recovery.ImportAsync(_endpoint, envelope, reference, item.Body, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception error)
        {
            // Requeue without consuming a quorum queue delivery attempt when the store is down.
            telemetry.Failed(error);
            await telemetry.SettleAsync(_deadLetters, "requeue",
                () => channel.BasicNackAsync(item.DeliveryTag, multiple: false, requeue: true));
            throw;
        }

        // A failed acknowledgement may have reached the broker. Never settle twice.
        await telemetry.SettleAsync(_deadLetters, "ack",
            () => channel.BasicAckAsync(item.DeliveryTag, multiple: false, cancellationToken));
    }

    private void ValidateOrigin(IReadOnlyBasicProperties properties)
    {
        var headers = properties.Headers;
        if (headers is null || !headers.TryGetValue("x-first-death-queue", out var first) || !Matches(first)
            || headers.TryGetValue("x-last-death-queue", out var last) && !Matches(last))
        {
            throw new InvalidOperationException("The dead letter does not identify the configured receiver as its original queue.");
        }
    }

    private bool Matches(object? queue) => queue switch
    {
        byte[] bytes => bytes.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(_queue)),
        string name => name == _queue,
        _ => false
    };

    // RabbitMQ delivery tags are channel-local and change on redelivery. A malformed
    // message without an ID has only its dedicated source and content to identify it.
    private string Reference(string? id, ReadOnlyMemory<byte> body)
    {
        using var hash = SHA256.Create();
        Span<byte> digest = stackalloc byte[32];
        if (!hash.TryComputeHash(body.Span, digest, out _))
        {
            throw new InvalidOperationException("Failed to identify the dead letter.");
        }
        return DeliveryIdentity.ConsumerKey($"{_endpoint.Binding}:{BitConverter.ToString(digest.ToArray())}:{id}");
    }
}
