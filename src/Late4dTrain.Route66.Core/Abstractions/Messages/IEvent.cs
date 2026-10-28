namespace Late4dTrain.Route66.Abstractions.Messages;

public interface IEvent
{
    Guid CorrelationId { get; set; }
}
