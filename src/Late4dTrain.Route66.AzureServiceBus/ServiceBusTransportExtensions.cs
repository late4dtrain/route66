using System;
using Azure.Messaging.ServiceBus;

namespace Late4dTrain.Route66.AzureServiceBus;

internal static class ServiceBusTransportExtensions
{
    private const string Route66MessageType = "Route66MessageType";

    public static void SetTransportTypeProperty<T>(this ServiceBusMessage message)
    {
        message.ApplicationProperties[Route66MessageType] = typeof(T).GetTypeNameWithAssembly();
    }

    private static string GetTypeNameWithAssembly(this Type type)
    {
        return $"{type.FullName}, {type.Assembly.GetName().Name}";
    }
}
