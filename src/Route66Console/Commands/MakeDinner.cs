using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

namespace Route66Console.Commands;

[MessageType("com.late4dtrain.dinner.make.v1")]
public class MakeDinner(Guid correlationId, string name) : ICommand
{
    public Guid CorrelationId { get; set; } = correlationId;

    public string Name { get; set; } = name;
}
