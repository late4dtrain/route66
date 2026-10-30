using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

namespace Route66Console.Commands;

[MessageType("com.late4dtrain.dinner.make.v1")]
public class MakeDinner(string name) : ICommand
{
    public string Name { get; set; } = name;
}
