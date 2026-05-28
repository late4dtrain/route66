namespace Late4dTrain.Route66.Abstractions.Messages;

public interface IQuery<TResult>
{
    Guid CorrelationId { get; set; }
}
