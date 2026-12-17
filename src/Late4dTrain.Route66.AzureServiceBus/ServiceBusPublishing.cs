using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Batching;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.AzureServiceBus;

internal static class ServiceBusPublishing
{
    // Keep the ordinary unbounded path free of an admission task and start the producer
    // span only after a bounded caller owns a permit.
    public static async Task<TResult> RecordAdmittedAsync<TResult>(DestinationGate capacity, Route66Metrics metrics,
        string operation, string destination, CancellationToken token, Func<MessageSendTelemetry, AdmissionLease, Task<TResult>> send)
    {
        using var lease = await capacity.EnterAsync(token);
        return await MessageSendTelemetry.RecordAsync(metrics, ServiceBusTelemetry.MessagingSystem, operation, destination,
            telemetry => send(telemetry, lease));
    }

    // Classify only failures crossing an SDK boundary. A serializer or handler can also throw a timeout.
    private static void RecordFailure(AdmissionLease? lease, Exception failure, CancellationToken token)
    {
        if (lease is null || token.IsCancellationRequested) return;
        switch (failure)
        {
            case ServiceBusException { IsTransient: true, Reason: ServiceBusFailureReason.ServiceBusy or ServiceBusFailureReason.QuotaExceeded }:
                lease.Failure(throttled: true);
                break;
            case ServiceBusException { IsTransient: true, Reason: ServiceBusFailureReason.ServiceTimeout or ServiceBusFailureReason.ServiceCommunicationProblem }:
            case TimeoutException or IOException or SocketException:
                lease.Failure();
                break;
        }
    }

    public static Task SendAsync(ServiceBusSender sender, ServiceBusMessage message, AdmissionLease? lease, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return lease is null ? sender.SendMessageAsync(message, token) : SendWithLeaseAsync(sender, message, lease, token);
    }

    private static async Task SendWithLeaseAsync(ServiceBusSender sender, ServiceBusMessage message, AdmissionLease lease,
        CancellationToken token)
    {
        try
        {
            await sender.SendMessageAsync(message, token);
        }
        catch (Exception failure)
        {
            RecordFailure(lease, failure, token);
            throw;
        }
        lease.Success();
    }

    public static Task<long> ScheduleAsync(ServiceBusSender sender, ServiceBusMessage message, DateTimeOffset deliverAt,
        AdmissionLease? lease, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return lease is null ? sender.ScheduleMessageAsync(message, deliverAt, token)
            : ScheduleWithLeaseAsync(sender, message, deliverAt, lease, token);
    }

    private static async Task<long> ScheduleWithLeaseAsync(ServiceBusSender sender, ServiceBusMessage message,
        DateTimeOffset deliverAt, AdmissionLease lease, CancellationToken token)
    {
        long sequenceNumber;
        try
        {
            sequenceNumber = await sender.ScheduleMessageAsync(message, deliverAt, token);
        }
        catch (Exception failure)
        {
            RecordFailure(lease, failure, token);
            throw;
        }
        lease.Success();
        return sequenceNumber;
    }

    public static async Task SendBatchAsync<T>(BatchDispatch<T> batch, ServiceBusSender sender, MessageEnvelopeFactory factory,
        IMessageSerializer serializer, Func<MessageEnvelope, ServiceBusMessage> create, Route66Metrics metrics,
        DestinationGate? capacity, CancellationToken token) where T : IMessage
    {
        using var lease = capacity is null ? null : await capacity.EnterAsync(token, batch.Count);
        var groups = new List<ServiceBusMessageBatch>();
        try
        {
            // Keep contiguous groups in input order. Even the final item must fit before sending the first.
            ServiceBusMessageBatch? group = null;
            string? session = null;
            string? partition = null;
            for (var index = 0; index < batch.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var message = create(await batch.CreateEnvelopeAsync(index, factory, serializer, token));
                token.ThrowIfCancellationRequested();
                var previousSize = group?.SizeInBytes ?? 0;
                if (group is null || session != message.SessionId || partition != message.PartitionKey || !group.TryAddMessage(message))
                {
                    try
                    {
                        group = await sender.CreateMessageBatchAsync(token);
                    }
                    catch (Exception failure)
                    {
                        RecordFailure(lease, failure, token);
                        throw;
                    }
                    groups.Add(group);
                    if (!group.TryAddMessage(message))
                        throw new ArgumentException($"Item {index} cannot fit an empty Service Bus batch.", nameof(batch));
                    session = message.SessionId;
                    partition = message.PartitionKey;
                    previousSize = 0;
                }
                // Charge the SDK's actual encoded size, including the first item's batch overhead.
                batch.AddEncodedBytes(group.SizeInBytes - previousSize);
            }

            var first = 0;
            foreach (var sdkBatch in groups)
            {
                token.ThrowIfCancellationRequested();
                var end = first + sdkBatch.Count;
                await MessageSendTelemetry.RecordAsync(metrics, ServiceBusTelemetry.MessagingSystem, "send", sender.EntityPath, async telemetry =>
                {
                    telemetry.SetMessageCount(sdkBatch.Count);
                    for (var i = first; i < end; i++) batch.BeginSend(i);
                    try
                    {
                        await sender.SendMessagesAsync(sdkBatch, token);
                    }
                    catch (Exception failure)
                    {
                        RecordFailure(lease, failure, token);
                        if (failure is ServiceBusException
                            {
                                IsTransient: false, Reason: ServiceBusFailureReason.MessageSizeExceeded
                            or ServiceBusFailureReason.MessagingEntityDisabled or ServiceBusFailureReason.MessagingEntityNotFound
                            })
                        {
                            for (var i = first; i < end; i++) batch.Fail(i);
                        }
                        throw;
                    }
                    for (var i = first; i < end; i++) batch.Confirm(i);
                });
                first = end;
            }
            lease?.Success();
        }
        finally
        {
            foreach (var group in groups) group.Dispose();
        }
    }
}
