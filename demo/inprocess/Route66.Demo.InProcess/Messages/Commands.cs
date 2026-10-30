using Late4dTrain.Route66.Abstractions.Messages;

namespace Route66.Demo.InProcess.Messages;

// Commands ask for something to be done, and have exactly one handler.

public sealed record OrderDinner(Guid DinnerId, string Dish, int Guests) : ICommand;

public sealed record CookDinner(Guid DinnerId, string Dish) : ICommand;

public sealed record ServeDinner(Guid DinnerId) : ICommand;

// Only the dinner saga handles this: it schedules it when a dinner is ordered, and cancels it once the dinner is served.
public sealed record CheckOnDinner(Guid DinnerId) : ICommand;
