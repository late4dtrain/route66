using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Querying;

namespace Late4dTrain.Route66.Receiving;

// What a broker can deliver to this application's handlers: commands, events and queries.
public static class ReceivableMessages
{
    public static bool IsReceivable(Type messageType)
    {
        return typeof(ICommand).IsAssignableFrom(messageType)
            || typeof(IEvent).IsAssignableFrom(messageType)
            || QueryTypes.TryGetResultType(messageType, out _);
    }

    public static void EnsureReceivable(Type messageType)
    {
        if (!IsReceivable(messageType))
        {
            throw new InvalidOperationException($"Only commands, events and queries can be received; {messageType.FullName} is none of them.");
        }
    }
}
