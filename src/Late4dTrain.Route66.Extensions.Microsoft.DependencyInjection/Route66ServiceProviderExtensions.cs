using System;
using System.Collections.Generic;
using System.Linq;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public static class Route66ServiceProviderExtensions
{
    // For broker transports, from their route factories. Names the message type while the router is built, so two
    // brokered message types with the same name fail then instead of on their first send. In-process messages never
    // leave the process, so they aren't named and can't clash.
    public static MessageEnvelopeFactory GetEnvelopeFactoryFor(this IServiceProvider serviceProvider, Type messageType)
    {
        var envelopeFactory = serviceProvider.GetRequiredService<MessageEnvelopeFactory>();
        envelopeFactory.TypeNames.Get(messageType);

        return envelopeFactory;
    }

    // For broker transports, building what a receive loop accepts: each message type by its name on the wire.
    public static IReadOnlyDictionary<string, Type> GetMessageTypesByName(this IServiceProvider serviceProvider, IEnumerable<Type> messageTypes)
    {
        var envelopeFactory = serviceProvider.GetRequiredService<MessageEnvelopeFactory>();

        return messageTypes.ToDictionary(messageType => envelopeFactory.TypeNames.Get(messageType));
    }
}
