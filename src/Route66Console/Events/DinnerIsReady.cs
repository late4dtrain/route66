using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

namespace Route66Console.Events;

[MessageType("com.late4dtrain.dinner.ready.v1")]
public class DinnerIsReady(string dinnerName) : IEvent
{
    public string DinnerName { get; set; } = dinnerName;
}
