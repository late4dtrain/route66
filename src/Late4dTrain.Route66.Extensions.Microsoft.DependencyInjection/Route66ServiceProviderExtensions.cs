using System;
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
}
