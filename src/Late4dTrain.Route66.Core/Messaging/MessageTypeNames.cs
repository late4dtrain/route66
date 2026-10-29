using System.Collections.Concurrent;
using System.Reflection;

namespace Late4dTrain.Route66.Messaging;

public static class MessageTypeNames
{
    private static readonly ConcurrentDictionary<Type, string> Names = new();

    // The name from the type's MessageTypeAttribute, or its full .NET name (without the assembly) when it has none.
    public static string Get(Type messageType)
    {
        return Names.GetOrAdd(messageType, type =>
            type.GetCustomAttribute<MessageTypeAttribute>(inherit: false)?.Name ?? type.FullName ?? type.Name);
    }
}
