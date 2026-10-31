using Late4dTrain.Route66.Abstractions.Messages;

namespace Route66.Demo.ServiceBus.Api;

public sealed record DinnerView(
    Guid DinnerId,
    string Dish,
    string Status,
    DateTimeOffset OrderedAt,
    DateTimeOffset? ReadyAt);

// A query answered in-process, here, beside the messages going over Service Bus.
public sealed record GetDinner(Guid DinnerId) : IQuery<DinnerView?>;