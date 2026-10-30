using Late4dTrain.Route66.Sagas;
using Route66.Demo.Mixed.Contracts;

namespace Route66.Demo.Mixed.Api;

// Serves a table its drinks and dinner together, keyed by the order's ID. Its messages each go where their type is
// routed: it starts from an in-process event, orders over RabbitMQ and Service Bus, waits for an event from each broker,
// and finishes with an in-process event. The saga only sees messages; the routes decide the transports.
public sealed class TableSaga(ILogger<TableSaga> logger) :
    ISagaHandler<TableSagaState, OrderTaken>,
    ISagaHandler<TableSagaState, DrinksAreReady>,
    ISagaHandler<TableSagaState, DinnerIsReady>
{
    public const string Name = "table";

    public async Task HandleAsync(ISagaContext<TableSagaState, OrderTaken> context, CancellationToken cancellationToken = default)
    {
        context.State.Table = context.Message.Table;
        context.State.Dish = context.Message.Dish;
        context.State.Drink = context.Message.Drink;

        // Both held until the state is saved, then sent: drinks to the bar over RabbitMQ, dinner to the kitchen over
        // Service Bus.
        await context.SendAsync(new OrderDrinks(context.Message.OrderId, context.Message.Drink), cancellationToken);
        await context.SendAsync(new OrderDinner(context.Message.OrderId, context.Message.Dish), cancellationToken);
    }

    public async Task HandleAsync(ISagaContext<TableSagaState, DrinksAreReady> context, CancellationToken cancellationToken = default)
    {
        context.State.DrinksReady = true;
        await ServeIfAllReadyAsync(context, context.Message.OrderId, cancellationToken);
    }

    public async Task HandleAsync(ISagaContext<TableSagaState, DinnerIsReady> context, CancellationToken cancellationToken = default)
    {
        context.State.DinnerReady = true;
        await ServeIfAllReadyAsync(context, context.Message.OrderId, cancellationToken);
    }

    private async Task ServeIfAllReadyAsync<TMessage>(ISagaContext<TableSagaState, TMessage> context, Guid orderId, CancellationToken cancellationToken)
    {
        var state = context.State;
        if (!state.DrinksReady || !state.DinnerReady)
        {
            logger.LogInformation("Table {Table}: {Ready} is ready; waiting for {Waiting}.",
                state.Table, state.DrinksReady ? state.Drink : state.Dish, state.DrinksReady ? state.Dish : state.Drink);
            return;
        }

        logger.LogInformation("Table {Table}: {Drink} and {Dish} are both ready; serving them together.", state.Table, state.Drink, state.Dish);
        await context.PublishAsync(new TableServed(orderId), cancellationToken);
        context.Finish();
    }
}

public sealed class TableSagaState
{
    public int Table { get; set; }
    public string Dish { get; set; } = string.Empty;
    public string Drink { get; set; } = string.Empty;
    public bool DrinksReady { get; set; }
    public bool DinnerReady { get; set; }
}
