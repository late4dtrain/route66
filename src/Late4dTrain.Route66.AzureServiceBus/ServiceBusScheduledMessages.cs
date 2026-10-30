using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.AzureServiceBus;

// A scheduled message's id is its Service Bus sequence number, which only means something on the queue or topic that
// scheduled it, so the route's own sender cancels it.
internal static class ServiceBusScheduledMessages
{
    public static string ToId(long sequenceNumber)
    {
        return sequenceNumber.ToString(CultureInfo.InvariantCulture);
    }

    public static async Task<bool> CancelAsync(ServiceBusSender sender, string scheduledMessageId, ILogger logger, CancellationToken cancellationToken)
    {
        if (!long.TryParse(scheduledMessageId, NumberStyles.None, CultureInfo.InvariantCulture, out var sequenceNumber))
        {
            ServiceBusLog.ScheduledMessageNotCancelled(logger, scheduledMessageId, sender.EntityPath);
            return false;
        }

        try
        {
            await sender.CancelScheduledMessageAsync(sequenceNumber, cancellationToken);
            ServiceBusLog.ScheduledMessageCancelled(logger, sequenceNumber, sender.EntityPath);
            return true;
        }
        catch (ServiceBusException exception) when (exception.Reason == ServiceBusFailureReason.MessageNotFound)
        {
            // Already enqueued, already cancelled, or never scheduled here.
            ServiceBusLog.ScheduledMessageNotCancelled(logger, scheduledMessageId, sender.EntityPath);
            return false;
        }
    }
}
