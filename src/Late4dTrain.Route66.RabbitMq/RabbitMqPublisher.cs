using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Batching;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Late4dTrain.Route66.RabbitMq;

internal static class RabbitMqPublisher
{
    // A rejected admission has no broker attempt or send span. Query leases also end before the reply wait.
    public static async Task<TResult> SendAdmittedAsync<TResult>(DestinationGate gate, Route66Metrics metrics, string destination,
        CancellationToken token, Func<MessageSendTelemetry, AdmissionLease, Task<TResult>> send)
    {
        using var admission = await gate.EnterAsync(token);
        return await MessageSendTelemetry.RecordAsync(metrics, RabbitMqTelemetry.MessagingSystem, "publish", destination,
            telemetry => send(telemetry, admission));
    }

    // Count only broker activity. Serialization, query reply waits and handler failures stay outside this boundary.
    public static Task ConfirmAsync(AdmissionLease? admission, Task publish, CancellationToken token,
        PendingQueries.Request? query = null) =>
        admission is null ? publish : ObserveAsync(admission, publish, token, query);

    private static async Task ObserveAsync(AdmissionLease admission, Task publish, CancellationToken token,
        PendingQueries.Request? query)
    {
        try
        {
            await publish;
            admission.Success();
        }
        // A query can exhaust its local budget while waiting for the shared channel, before any broker publish.
        catch (Exception error) when (!token.IsCancellationRequested && query?.IsCancellationRequested != true &&
            error is not QueryTimeoutException)
        {
            var code = (error as OperationInterruptedException)?.ShutdownReason?.ReplyCode;
            if (code is Constants.ResourceError or Constants.ConnectionForced or Constants.InternalError ||
                error is PublishException { IsReturn: false } or TimeoutException or OperationCanceledException or SocketException ||
                error is IOException && error.GetBaseException() is not AuthenticationFailureException)
                admission.Failure(throttled: code == Constants.ResourceError);
            throw;
        }
    }

    public static async Task SendBatchAsync<T>(BatchDispatch<T> batch, MessageEnvelopeFactory factory, IMessageSerializer serializer,
        RabbitMqConnection connection, DestinationGate? gate, Route66Metrics metrics, string exchange, string key,
        bool mandatory, CancellationToken token)
        where T : IMessage
    {
        using var admission = gate is null ? null : await gate.EnterAsync(token, count: batch.Count);
        var items = new (BasicProperties Properties, MessageEnvelope Envelope)[batch.Count];
        var destination = RabbitMqTelemetry.PublishDestination(exchange, key);
        // Basic.Publish has a 7-byte method prefix/flags, two short strings and the 8-byte frame wrapper.
        var methodBytes = 15 + ShortString(exchange) + ShortString(key);
        var maxHeader = 0L;
        for (var i = 0; i < items.Length; i++)
        {
            var envelope = await batch.CreateEnvelopeAsync(i, factory, serializer, token);
            var properties = RabbitMqMessageFactory.CreateProperties(envelope);
            ShortString(properties.MessageId!);
            ShortString(properties.CorrelationId!);
            ShortString(properties.Type!);
            ShortString(properties.ContentType!);
            foreach (var name in properties.Headers!.Keys) ShortString(name);
            // Include the content frame wrapper, class/weight/body size and the tracking header added by the SDK.
            var headerBytes = 20L + ((IAmqpWriteable)properties).GetRequiredBufferSize()
                + ShortString(Constants.PublishSequenceNumberHeader) + 1 + sizeof(long);
            maxHeader = Math.Max(maxHeader, headerBytes);
            batch.AddEncodedBytes(methodBytes + headerBytes + envelope.Data.Length);
            items[i] = (properties, envelope);
        }

        token.ThrowIfCancellationRequested();
        await ConfirmAsync(admission, connection.PublishBatchAsync(async (channel, broker, checkConnection) =>
        {
            // Headers must fit a single frame. Body frames can split at the negotiated frame limit.
            var frameMax = broker.FrameMax == 0 ? int.MaxValue : (long)broker.FrameMax;
            if (Math.Max(maxHeader, methodBytes) > frameMax)
                throw new ArgumentOutOfRangeException(nameof(batch), "RabbitMQ properties exceed the negotiated frame size.");
            var payloadMax = frameMax - 8;
            foreach (var item in items)
                batch.AddEncodedBytes(8 * ((item.Envelope.Data.Length + payloadMax - 1) / payloadMax));

            for (var i = 0; i < items.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                checkConnection();
                var index = i;
                await MessageSendTelemetry.RecordAsync(metrics, RabbitMqTelemetry.MessagingSystem, "publish", destination, async telemetry =>
                {
                    var (properties, envelope) = items[index];
                    if (key.Length > 0) telemetry.SetTag(RabbitMqTelemetry.RoutingKeyTag, key);
                    telemetry.SetMessage(envelope);
                    batch.BeginSend(index);
                    try
                    {
                        await channel.BasicPublishAsync(exchange, key, mandatory, properties, envelope.Data, token);
                        batch.Confirm(index);
                    }
                    catch (PublishException)
                    {
                        batch.Fail(index); // Nack or mandatory return. A lost connection leaves the outcome unknown.
                        throw;
                    }
                });
            }
        }, token), token);
    }

    private static int ShortString(string value)
    {
        var length = Encoding.UTF8.GetByteCount(value);
        if (length > byte.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(value), "An AMQP short string cannot exceed 255 UTF-8 bytes.");
        return 1 + length;
    }
}
