using System.Collections.Concurrent;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Route66.Demo.RabbitMq.Contracts;

namespace Route66.Demo.RabbitMq.Api;

// The dinners this API has ordered, and whether the kitchen has said they're ready. In memory, for the demo.
public sealed class DinnerBoard
{
    private readonly ConcurrentDictionary<Guid, DinnerView> _dinners = new();

    public DinnerView? Find(Guid dinnerId)
    {
        return _dinners.GetValueOrDefault(dinnerId);
    }

    public void Ordered(Guid dinnerId, string dish)
    {
        _dinners[dinnerId] = new DinnerView(dinnerId, dish, "ordered", DateTimeOffset.UtcNow, null);
    }

    public void Ready(Guid dinnerId)
    {
        _dinners.AddOrUpdate(
            dinnerId,
            _ => throw new InvalidOperationException($"Dinner {dinnerId} wasn't ordered here."),
            (_, dinner) => dinner with { Status = "ready", ReadyAt = DateTimeOffset.UtcNow });
    }
}

public sealed record DinnerView(Guid DinnerId, string Dish, string Status, DateTimeOffset OrderedAt, DateTimeOffset? ReadyAt);

// Queries are always in-process: this one runs here, beside the commands and events going over RabbitMQ.
public sealed record GetDinner(Guid DinnerId) : IQuery<DinnerView?>;

public sealed class GetDinnerHandler(DinnerBoard board) : IQueryHandler<GetDinner, DinnerView?>
{
    public Task<DinnerView?> HandleAsync(IQueryContext<GetDinner> context, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(board.Find(context.Query.DinnerId));
    }
}

// Received from the api-dinner-events queue, which is bound to the dinner-events exchange. It arrives in the conversation the order
// began here, so the log scope shows the same correlation ID as the request that ordered it.
public sealed class DinnerIsReadyHandler(DinnerBoard board, ILogger<DinnerIsReadyHandler> logger) : IEventHandler<DinnerIsReady>
{
    public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("{Dish} is ready: off to the table.", context.Message.Dish);
        board.Ready(context.Message.DinnerId);
        return Task.CompletedTask;
    }
}
