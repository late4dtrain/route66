namespace Late4dTrain.Route66.Abstractions.Messages;

public interface ICommand
{
    Guid CorrelationId { get; set; }
}
