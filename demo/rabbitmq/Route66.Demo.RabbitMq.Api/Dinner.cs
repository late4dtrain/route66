using Late4dTrain.Route66.Abstractions.Messages;

namespace Route66.Demo.RabbitMq.Api;

public sealed record DinnerView(
    Guid DinnerId,
    string Dish,
    string Status,
    DateTimeOffset OrderedAt,
    DateTimeOffset? ReadyAt,
    long BoardVersion = 0,
    bool Notified = false);

// A query answered directly, here, beside the messages going over RabbitMQ.
public sealed record GetDinner(Guid DinnerId) : IQuery<DinnerView?>;
