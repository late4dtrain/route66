using Late4dTrain.Route66.Abstractions.Messages;

namespace Route66Console.Commands;

public class MakeDinner(Guid correlationId, string name) : ICommand
{
    public Guid CorrelationId { get; set; } = correlationId;

    public string Name { get; set; } = name;
}
