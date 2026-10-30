using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.InProcess.Messages;

namespace Route66.Demo.InProcess.Handlers;

public sealed class GetDinnerHandler(DinnerBoard board) : IQueryHandler<GetDinner, DinnerView?>
{
    public Task<DinnerView?> HandleAsync(IQueryContext<GetDinner> context, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(board.Find(context.Query.DinnerId));
    }
}
