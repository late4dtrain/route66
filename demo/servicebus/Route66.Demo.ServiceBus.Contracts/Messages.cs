using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

namespace Route66.Demo.ServiceBus.Contracts;

// The commands use the MessageTypePrefix in appsettings.json and the class name in snake_case:
// com.late4dtrain.dinners.order_dinner, and so on. Those names are also how appsettings.json routes them.

// Sent by the API to the order-dinner queue; the kitchen cooks it.
public sealed record OrderDinner(Guid DinnerId, string Dish, int Guests) : ICommand;

// Scheduled by the API to the chase-dinner queue, to chase a dinner that's taking too long; cancelled if it isn't needed.
public sealed record ChaseDinner(Guid DinnerId) : ICommand;

// Published by the kitchen to the dinner-events topic once a dinner is cooked. Both the API and the kitchen subscribe.
[MessageType("com.late4dtrain.dinners.dinner_is_ready")]
public sealed record DinnerIsReady(Guid DinnerId, string Dish, long Version = 1) : IEvent;
