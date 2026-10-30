namespace Late4dTrain.Route66.Messaging;

// What scheduling a message returns. Store Id with your own data to cancel the message later, for example from
// another request or after a restart. Its format belongs to the transport that scheduled the message.
public class ScheduledMessage
{
    public ScheduledMessage(string id, DateTimeOffset deliverAt)
    {
        Id = id;
        DeliverAt = deliverAt;
    }

    public string Id { get; }
    public DateTimeOffset DeliverAt { get; }
}
