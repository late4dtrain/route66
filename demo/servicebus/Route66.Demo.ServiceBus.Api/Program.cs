using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Route66.Demo.ServiceBus.Api;
using Route66.Demo.ServiceBus.Contracts;

var builder = WebApplication.CreateBuilder(args);

// Keeps the console readable; see the in-process demo.
builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

builder.Services.AddSingleton<DinnerBoard>();
builder.Services.AddTransient<IQueryHandler<GetDinner, DinnerView?>, GetDinnerHandler>();
builder.Services.AddTransient<IEventHandler<DinnerIsReady>, DinnerIsReadyHandler>();

// Everything about Service Bus, routes included, is in the Route66 section of appsettings.json; only the connection
// string comes from elsewhere (see the README). The query is routed in code, to the in-process transport.
builder.Services.AddRoute66(builder.Configuration.GetSection("Route66"), route66 =>
{
    route66.UseAzureServiceBus();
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

// A command, sent to the order-dinner queue for the kitchen.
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

// A schedule: Service Bus holds the ChaseDinner and enqueues it later. Its ID, a sequence number, cancels it until then.
dinners.MapPost("/{dinnerId:guid}/chase", async (Guid dinnerId, int? inSeconds, ICommandRouter router, CancellationToken cancellationToken) =>
{
    var scheduled = await router.ScheduleSendAsync(new ChaseDinner(dinnerId), TimeSpan.FromSeconds(inSeconds ?? 30), cancellationToken);

    return Results.Accepted(value: new { scheduledMessageId = scheduled.Id, deliverAt = scheduled.DeliverAt });
});

dinners.MapDelete("/chases/{scheduledMessageId}", async (string scheduledMessageId, ICommandRouter router, CancellationToken cancellationToken) =>
    await router.CancelScheduledSendAsync<ChaseDinner>(scheduledMessageId, cancellationToken)
        ? Results.NoContent()
        : Results.Conflict(new { error = "Too late to cancel: Service Bus has enqueued it already, or never scheduled it." }));

app.Run();

public sealed record OrderRequest(string Dish, int Guests);
