using System;

namespace Late4dTrain.Route66.AzureServiceBus;

// Service Bus's names in the OpenTelemetry semantic conventions for messaging.
internal static class ServiceBusTelemetry
{
    public const string MessagingSystem = "servicebus";
    public const string DeliveryCountTag = "messaging.servicebus.message.delivery_count";
    public const string EnqueuedTimeTag = "messaging.servicebus.message.enqueued_time";

    private const string SubscriptionsSegment = "/Subscriptions/";

    // A processor's entity path is "{queue}" or "{topic}/Subscriptions/{subscription}".
    public static (string DestinationName, string? SubscriptionName) SplitEntityPath(string entityPath)
    {
        var index = entityPath.IndexOf(SubscriptionsSegment, StringComparison.OrdinalIgnoreCase);

        return index < 0
            ? (entityPath, null)
            : (entityPath.Substring(0, index), entityPath.Substring(index + SubscriptionsSegment.Length));
    }
}
