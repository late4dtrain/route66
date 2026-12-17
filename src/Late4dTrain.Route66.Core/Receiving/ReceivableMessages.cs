using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Querying;

namespace Late4dTrain.Route66.Receiving;

// What a broker can deliver to this application's handlers: commands, events and queries.
public static class ReceivableMessages
{
    /// <summary>Only contracts dispatched as events can opt into a required subscriber.</summary>
    public static void EnsureEvent(Type messageType)
    {
        if (messageType is null)
        {
            throw new ArgumentNullException(nameof(messageType));
        }
        if (messageType.ContainsGenericParameters || !typeof(IEvent).IsAssignableFrom(messageType) || typeof(ICommand).IsAssignableFrom(messageType)
            || QueryTypes.TryGetResultType(messageType, out _))
        {
            throw new InvalidOperationException($"RequireHandler applies only to events. {messageType.FullName} is not a closed event contract.");
        }
    }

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
