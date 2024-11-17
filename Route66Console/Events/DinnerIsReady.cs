using Late4dTrain.Route66.Abstractions.Messages;

namespace Route66Console.Events;

public class DinnerIsReady(Guid correlationId, string dinnerName) : IEvent
{
    public Guid CorrelationId { get; set; } = correlationId;
    public string DinnerName { get; set; } = dinnerName;
}
