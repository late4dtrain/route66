using Late4dTrain.Route66.Abstractions.Messages;

namespace Route66.Demo.Mixed.Contracts;

// Named on the wire by the MessageTypePrefix each program sets and the class name: com.late4dtrain.restaurant.order_dinner…

// Over Azure Service Bus, between the API and the kitchen.
public sealed record OrderDinner(Guid OrderId, string Dish) : ICommand;

public sealed record DinnerIsReady(Guid OrderId, string Dish) : IEvent;

// Over RabbitMQ, between the API and the bar.
public sealed record OrderDrinks(Guid OrderId, string Drink) : ICommand;

public sealed record DrinksAreReady(Guid OrderId, string Drink) : IEvent;
