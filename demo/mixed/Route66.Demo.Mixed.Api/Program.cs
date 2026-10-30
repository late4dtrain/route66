using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Sagas;
using Route66.Demo.Mixed.Api;
using Route66.Demo.Mixed.Contracts;

var builder = WebApplication.CreateBuilder(args);

// Keeps the console readable; see the in-process demo.
builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

builder.Services.AddSingleton<OrderBoard>();
builder.Services.AddTransient<ICommandHandler<TakeOrder>, TakeOrderHandler>();
builder.Services.AddTransient<IQueryHandler<GetOrder, OrderView?>, GetOrderHandler>();
builder.Services.AddTransient<IEventHandler<OrderTaken>, OrderBoardProjection>();
builder.Services.AddTransient<IEventHandler<DrinksAreReady>, OrderBoardProjection>();
builder.Services.AddTransient<IEventHandler<DinnerIsReady>, OrderBoardProjection>();
builder.Services.AddTransient<IEventHandler<TableServed>, OrderBoardProjection>();

var serviceBusConnectionString = builder.Configuration.GetConnectionString("ServiceBus")
    ?? throw new InvalidOperationException("Set ConnectionStrings:ServiceBus, for example as the environment variable ConnectionStrings__ServiceBus.");
var rabbitMqConnectionString = builder.Configuration.GetConnectionString("RabbitMq")
    ?? throw new InvalidOperationException("Set ConnectionStrings:RabbitMq, in appsettings.json or as ConnectionStrings__RabbitMq.");

// One router, three transports: each message type goes where it's routed, and code that sends it doesn't know which.
builder.Services.AddRoute66(route66 =>
{
    route66.Source = new Uri("https://late4dtrain.com/demo/mixed/api");
    route66.MessageTypePrefix = "com.late4dtrain.restaurant";

    // In-process: taking the order, the events about it, and the query. Nothing here leaves the API.
    route66.UseInProcess(inProcess =>
    {
        inProcess.RegisterHandlersFor<TakeOrder>();
        inProcess.RegisterHandlersFor<OrderTaken>();
        inProcess.RegisterHandlersFor<TableServed>();
        inProcess.RegisterHandlersFor<GetOrder>();
    });

    // Azure Service Bus: dinners, to and from the kitchen.
    var serviceBus = route66.UseAzureServiceBus(serviceBusConnectionString, serviceBus =>
    {
        serviceBus.Send<OrderDinner>().To("kitchen-orders");
        serviceBus.Receive<DinnerIsReady>().From("kitchen-events", "front-of-house");
    });

    // RabbitMQ: drinks, to and from the bar.
    var rabbitMq = route66.UseRabbitMq(rabbitMqConnectionString, rabbitMq =>
    {
        rabbitMq.Send<OrderDrinks>().To("bar-orders");
        rabbitMq.Receive<DrinksAreReady>().From("front-of-house").BoundTo("bar-events", "drinks.ready");
    });

    if (builder.Environment.IsDevelopment())
    {
        serviceBus.EnsureCreated();
        rabbitMq.EnsureCreated();
    }

    // The table saga, whose messages travel all three ways.
    route66.UseSagas(sagas =>
    {
        sagas.UseInMemoryStore();
        sagas.Add<TableSaga, TableSagaState>()
            .Named(TableSaga.Name)
            .StartsWith<OrderTaken>(message => message.OrderId)
            .ContinuesWith<DrinksAreReady>(message => message.OrderId)
            .ContinuesWith<DinnerIsReady>(message => message.OrderId);
    });
});

var app = builder.Build();

// Everything a request sends joins one conversation: the caller's X-Correlation-Id, or a new one. It crosses both
// brokers and comes back.
app.Use(async (context, next) =>
{
    var correlationId = context.Request.Headers["X-Correlation-Id"].FirstOrDefault() ?? Guid.NewGuid().ToString();
    context.Response.Headers["X-Correlation-Id"] = correlationId;

    using (MessageScope.BeginConversation(correlationId))
    {
        await next(context);
    }
});

var orders = app.MapGroup("/orders");

// An in-process command; the saga takes it from there, over both brokers.
orders.MapPost("/", async (OrderRequest order, ICommandRouter router, CancellationToken cancellationToken) =>
{
    var orderId = Guid.NewGuid();
    await router.SendAsync(new TakeOrder(orderId, order.Table, order.Dish, order.Drink), cancellationToken);

    return Results.Accepted($"/orders/{orderId}", new { orderId });
});

// An in-process query: drinks and dinner ready times, and "served" once the saga has both.
orders.MapGet("/{orderId:guid}", async (Guid orderId, IQueryRouter router, CancellationToken cancellationToken) =>
    await router.QueryAsync<GetOrder, OrderView?>(new GetOrder(orderId), cancellationToken) is { } order
        ? Results.Ok(order)
        : Results.NotFound());

// The table saga's stored state, while it waits.
orders.MapGet("/{orderId:guid}/saga", async (Guid orderId, ISagaStateStore store, CancellationToken cancellationToken) =>
    await store.FindAsync(TableSaga.Name, orderId.ToString(), cancellationToken) is { State: { } state }
        ? Results.Text(state, "application/json")
        : Results.NotFound(new { error = "No table saga is running for it: it was never ordered, or the table has been served." }));

app.Run();

public sealed record OrderRequest(int Table, string Dish, string Drink);
