using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

namespace Route66.Demo.RabbitMq.Contracts;

// The commands use the MessageTypePrefix both programs set and the class name in snake_case:
// com.late4dtrain.dinners.order_dinner, and so on.

// Sent by the API straight to the order-dinner queue; the kitchen cooks it.
public sealed record OrderDinner(Guid DinnerId, string Dish, int Guests) : ICommand;

// Scheduled by the API to the chase-dinner queue, to chase a dinner that's taking too long.
public sealed record ChaseDinner(Guid DinnerId) : ICommand;

// Published by the kitchen to the dinner-events exchange, with routing key dinner.ready, once a dinner is cooked. The
// API's two queues and the kitchen's queue each receive a copy.
[MessageType("com.late4dtrain.dinners.dinner_is_ready")]
public sealed record DinnerIsReady(Guid DinnerId, string Dish, long Version = 1) : IEvent;
