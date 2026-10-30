using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Route66.Demo.RabbitMq.Api;
using Route66.Demo.RabbitMq.Contracts;

var builder = WebApplication.CreateBuilder(args);

// Keeps the console readable; see the in-process demo.
builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

builder.Services.AddSingleton<DinnerBoard>();
builder.Services.AddTransient<IQueryHandler<GetDinner, DinnerView?>, GetDinnerHandler>();
builder.Services.AddTransient<IEventHandler<DinnerIsReady>, DinnerIsReadyHandler>();

// Routes in code; the Service Bus demo also shows the same kind of set-up in appsettings.json. The connection string is
// the one setting that differs between environments, so it comes from configuration.
var connectionString = builder.Configuration.GetConnectionString("RabbitMq")
    ?? throw new InvalidOperationException("Set ConnectionStrings:RabbitMq, in appsettings.json or as ConnectionStrings__RabbitMq.");

builder.Services.AddRoute66(route66 =>
{
    route66.Source = new Uri("https://late4dtrain.com/demo/rabbitmq/api");
    route66.MessageTypePrefix = "com.late4dtrain.dinners";

    var rabbitMq = route66.UseRabbitMq(connectionString, rabbitMq =>
    {
        rabbitMq.Send<OrderDinner>().To("order-dinner");
        rabbitMq.Send<ChaseDinner>().To("chase-dinner");

        // The kitchen publishes DinnerIsReady; BoundTo tells EnsureCreated which exchange this queue gets it from.
        rabbitMq.Receive<DinnerIsReady>().From("api-dinner-events").BoundTo("dinner-events", "dinner.ready");
    });

    // Declares the queues, the exchange and the binding at startup, while developing.
    if (builder.Environment.IsDevelopment())
    {
        rabbitMq.EnsureCreated();
    }

    route66.UseInProcess(inProcess => inProcess.RegisterHandlersFor<GetDinner>());
});

var app = builder.Build();

// Everything a request sends joins one conversation: the caller's X-Correlation-Id, or a new one. It goes with the
// messages to the kitchen and comes back with DinnerIsReady.
app.Use(async (context, next) =>
{
    var correlationId = context.Request.Headers["X-Correlation-Id"].FirstOrDefault() ?? Guid.NewGuid().ToString();
    context.Response.Headers["X-Correlation-Id"] = correlationId;

    using (MessageScope.BeginConversation(correlationId))
    {
        await next(context);
    }
});

var dinners = app.MapGroup("/dinners");

// A command, sent through the default exchange to the order-dinner queue.
dinners.MapPost("/", async (OrderRequest order, DinnerBoard board, ICommandRouter router, CancellationToken cancellationToken) =>
{
    var dinnerId = Guid.NewGuid();
    board.Ordered(dinnerId, order.Dish);
    await router.SendAsync(new OrderDinner(dinnerId, order.Dish, order.Guests), cancellationToken);

    return Results.Accepted($"/dinners/{dinnerId}", new { dinnerId });
});

// A query, in-process: "ordered" until the kitchen's DinnerIsReady arrives, then "ready".
dinners.MapGet("/{dinnerId:guid}", async (Guid dinnerId, IQueryRouter router, CancellationToken cancellationToken) =>
    await router.QueryAsync<GetDinner, DinnerView?>(new GetDinner(dinnerId), cancellationToken) is { } dinner
        ? Results.Ok(dinner)
        : Results.NotFound());

// A schedule: the chase-dinner quorum queue holds the ChaseDinner until it's due.
dinners.MapPost("/{dinnerId:guid}/chase", async (Guid dinnerId, int? inSeconds, ICommandRouter router, CancellationToken cancellationToken) =>
{
    var scheduled = await router.ScheduleSendAsync(new ChaseDinner(dinnerId), TimeSpan.FromSeconds(inSeconds ?? 30), cancellationToken);

    return Results.Accepted(value: new { scheduledMessageId = scheduled.Id, deliverAt = scheduled.DeliverAt });
});

// RabbitMQ can't withdraw a particular waiting message, so this always answers no: the kitchen still gets the chase.
dinners.MapDelete("/chases/{scheduledMessageId}", async (string scheduledMessageId, ICommandRouter router, CancellationToken cancellationToken) =>
    await router.CancelScheduledSendAsync<ChaseDinner>(scheduledMessageId, cancellationToken)
        ? Results.NoContent()
        : Results.Conflict(new { error = "RabbitMQ can't withdraw a scheduled message: the kitchen will still be chased." }));

app.Run();

public sealed record OrderRequest(string Dish, int Guests);
