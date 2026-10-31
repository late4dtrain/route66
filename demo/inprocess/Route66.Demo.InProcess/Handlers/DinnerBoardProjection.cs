using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.InProcess.DataStores;
using Route66.Demo.InProcess.Messages;

namespace Route66.Demo.InProcess.Handlers;

// Keeps the dinner board up to date. One of several handlers for each of these events: the dinner saga handles the
// first three as well, and ChefHandler hears reviews too.
public sealed class DinnerBoardProjection(IDinnerDataStore dinners) :
    IEventHandler<DinnerOrdered>,
    IEventHandler<DinnerCooked>,
    IEventHandler<DinnerServed>,
    IEventHandler<DinnerReviewed>
{
    public Task HandleAsync(IMessageContext<DinnerOrdered> context, CancellationToken cancellationToken = default)
    {
        dinners.Ordered(context.Message.DinnerId, context.Message.Dish, context.Message.Guests);
        return Task.CompletedTask;
    }

    public Task HandleAsync(IMessageContext<DinnerCooked> context, CancellationToken cancellationToken = default)
    {
        dinners.Change(context.Message.DinnerId,
            dinner => dinner with { Status = "cooked", CookedAt = DateTimeOffset.UtcNow });
        return Task.CompletedTask;
    }

    public Task HandleAsync(IMessageContext<DinnerServed> context, CancellationToken cancellationToken = default)
    {
        dinners.Change(context.Message.DinnerId,
            dinner => dinner with { Status = "served", ServedAt = DateTimeOffset.UtcNow });
        return Task.CompletedTask;
    }

    public Task HandleAsync(IMessageContext<DinnerReviewed> context, CancellationToken cancellationToken = default)
    {
        dinners.Change(context.Message.DinnerId, dinner => dinner with { Stars = context.Message.Stars });
        return Task.CompletedTask;
    }
}