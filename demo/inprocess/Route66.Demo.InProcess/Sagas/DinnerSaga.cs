using Late4dTrain.Route66.Sagas;
using Route66.Demo.InProcess.Messages;

namespace Route66.Demo.InProcess.Sagas;

// Follows one dinner from its order until it's served, keyed by its DinnerId:
// - ordered: asks the kitchen to cook it, and schedules a CheckOnDinner in case the table waits too long;
// - cooked: notes it;
// - served: cancels the check and finishes, which deletes its state;
// - CheckOnDinner comes due first: warns, and checks again later, up to three times.
// The state lives in the saga store between steps; GET /dinners/{id}/saga shows it.
public sealed class DinnerSaga(ILogger<DinnerSaga> logger) :
    ISagaHandler<DinnerSagaState, DinnerOrdered>,
    ISagaHandler<DinnerSagaState, DinnerCooked>,
    ISagaHandler<DinnerSagaState, DinnerServed>,
    ISagaHandler<DinnerSagaState, CheckOnDinner>
{
    public const string Name = "dinner";

    private static readonly TimeSpan CheckAfter = TimeSpan.FromSeconds(20);
    private const int MaxChecks = 3;

    public async Task HandleAsync(ISagaContext<DinnerSagaState, DinnerOrdered> context, CancellationToken cancellationToken = default)
    {
        context.State.Dish = context.Message.Dish;
        context.State.Status = "ordered";

        // Held until this step's state is saved, then sent: if the step fails, the kitchen never hears of it.
        await context.SendAsync(new CookDinner(context.Message.DinnerId, context.Message.Dish), cancellationToken);

        // Scheduled straight away; its ID cancels it.
        var check = await context.ScheduleSendAsync(new CheckOnDinner(context.Message.DinnerId), CheckAfter, cancellationToken);
        context.State.ScheduledCheckId = check.Id;
    }

    public Task HandleAsync(ISagaContext<DinnerSagaState, DinnerCooked> context, CancellationToken cancellationToken = default)
    {
        context.State.Status = "cooked";
        return Task.CompletedTask;
    }

    public async Task HandleAsync(ISagaContext<DinnerSagaState, DinnerServed> context, CancellationToken cancellationToken = default)
    {
        if (context.State.ScheduledCheckId is { } scheduledCheckId)
        {
            await context.CancelScheduledSendAsync<CheckOnDinner>(scheduledCheckId, cancellationToken);
        }

        logger.LogInformation("{Dish} served after {Checks} checks; the saga is done.", context.State.Dish, context.State.Checks);
        context.Finish();
    }

    public async Task HandleAsync(ISagaContext<DinnerSagaState, CheckOnDinner> context, CancellationToken cancellationToken = default)
    {
        context.State.Checks++;
        logger.LogWarning("The table is still waiting for {Dish}, which is {Status} (check {Check} of {MaxChecks}).",
            context.State.Dish, context.State.Status, context.State.Checks, MaxChecks);

        context.State.ScheduledCheckId = context.State.Checks < MaxChecks
            ? (await context.ScheduleSendAsync(new CheckOnDinner(context.Message.DinnerId), CheckAfter, cancellationToken)).Id
            : null;
    }
}

// Stored as JSON between steps.
public sealed class DinnerSagaState
{
    public string Dish { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? ScheduledCheckId { get; set; }
    public int Checks { get; set; }
}
