using Late4dTrain.Route66.Abstractions.Messages;

namespace Route66.Demo.InProcess.Messages;

// Events say something has happened, and have any number of handlers.

public sealed record DinnerOrdered(Guid DinnerId, string Dish, int Guests) : IEvent;

public sealed record DinnerCooked(Guid DinnerId) : IEvent;

public sealed record DinnerServed(Guid DinnerId) : IEvent;

public sealed record DinnerReviewed(Guid DinnerId, int Stars, string Comment) : IEvent;
