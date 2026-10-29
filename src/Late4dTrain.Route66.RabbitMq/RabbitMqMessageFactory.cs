using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Messaging;
using RabbitMQ.Client;

namespace Late4dTrain.Route66.RabbitMq;

internal static class RabbitMqMessageFactory
{
    public static async Task<ReadOnlyMemory<byte>> CreateBodyAsync<TMessage>(TMessage message, IMessageSerializer serializer, CancellationToken cancellationToken)
        where TMessage : IMessage
    {
        var body = await serializer.SerializeAsync(message, cancellationToken);

        return Encoding.UTF8.GetBytes(body);
    }

    public static BasicProperties CreateProperties<TMessage>(TMessage message)
        where TMessage : IMessage
    {
        return new BasicProperties
        {
            CorrelationId = message.CorrelationId.ToString(),
            Persistent = true,
            Headers = new Dictionary<string, object?>
            {
                [MessageTypeHeader.Name] = MessageTypeHeader.GetValue(typeof(TMessage))
            }
        };
    }
}
