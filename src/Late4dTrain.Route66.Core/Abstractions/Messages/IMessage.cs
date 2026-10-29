namespace Late4dTrain.Route66.Abstractions.Messages;

public interface IMessage
{
    Guid CorrelationId { get; set; }
}
