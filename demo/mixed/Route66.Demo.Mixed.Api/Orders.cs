using Late4dTrain.Route66.Abstractions.Messages;
using Route66.Demo.Mixed.Contracts;

namespace Route66.Demo.Mixed.Api;

// The messages that never leave the API: routed in-process.
public sealed record TakeOrder(Guid OrderId, int Table, string Dish, string Drink) : ICommand;

public sealed record OrderTaken(Guid OrderId, int Table, string Dish, string Drink) : IEvent;

public sealed record TableServed(Guid OrderId) : IEvent;

public sealed record GetOrder(Guid OrderId) : IQuery<OrderView?>;

public sealed record OrderView(
    Guid OrderId,
    int Table,
    string Dish,
    string Drink,
    string Status,
    DateTimeOffset? DrinksReadyAt,
    DateTimeOffset? DinnerReadyAt);