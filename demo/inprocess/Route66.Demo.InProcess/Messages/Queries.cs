using Late4dTrain.Route66.Abstractions.Messages;

namespace Route66.Demo.InProcess.Messages;

// Queries ask for an answer, and have exactly one handler. They're always handled in-process.

public sealed record GetDinner(Guid DinnerId) : IQuery<DinnerView?>;

public sealed record DinnerView(
    Guid DinnerId,
    string Dish,
    int Guests,
    string Status,
    DateTimeOffset OrderedAt,
    DateTimeOffset? CookedAt,
    DateTimeOffset? ServedAt,
    int? Stars);
