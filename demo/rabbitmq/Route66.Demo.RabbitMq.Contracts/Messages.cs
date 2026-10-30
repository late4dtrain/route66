using Late4dTrain.Route66.Abstractions.Messages;

namespace Route66.Demo.RabbitMq.Contracts;

// On the wire, each is named by the MessageTypePrefix both programs set and its class name in snake_case:
// com.late4dtrain.dinners.order_dinner, and so on.

// Sent by the API straight to the order-dinner queue; the kitchen cooks it.
public sealed record OrderDinner(Guid DinnerId, string Dish, int Guests) : ICommand;

// Scheduled by the API to the chase-dinner queue, to chase a dinner that's taking too long.
public sealed record ChaseDinner(Guid DinnerId) : ICommand;

// Published by the kitchen to the dinner-events exchange, with routing key dinner.ready, once a dinner is cooked. The
// API's queue and the kitchen's queue are both bound to it, so each gets a copy.
public sealed record DinnerIsReady(Guid DinnerId, string Dish) : IEvent;
