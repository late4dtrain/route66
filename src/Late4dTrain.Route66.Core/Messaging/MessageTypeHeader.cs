namespace Late4dTrain.Route66.Messaging;

// Broker transports send the message type in this header so the receiving side can pick the type to deserialize into.
public static class MessageTypeHeader
{
    public const string Name = "Route66MessageType";

    public static string GetValue(Type messageType)
    {
        return $"{messageType.FullName}, {messageType.Assembly.GetName().Name}";
    }
}
