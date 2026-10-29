using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

namespace Route66Console.Events;

[MessageType("com.late4dtrain.dinner.ready.v1")]
public class DinnerIsReady(Guid correlationId, string dinnerName) : IEvent
{
    public Guid CorrelationId { get; set; } = correlationId;
    public string DinnerName { get; set; } = dinnerName;
}
