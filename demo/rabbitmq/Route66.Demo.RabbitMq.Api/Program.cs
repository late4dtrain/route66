using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Route66.Demo.RabbitMq.Api;
using Route66.Demo.RabbitMq.Api.DataStores;
using Route66.Demo.RabbitMq.Api.Handlers;
using Route66.Demo.RabbitMq.Contracts;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

builder.Services.AddSingleton<IDinnerDataStore, InMemoryDinnerDataStore>();
builder.Services.AddControllers();

builder.Services.AddRoute66(route66 =>
{
    route66.Source = new Uri("https://late4dtrain.com/demo/rabbitmq/api");
    route66.MessageTypePrefix = "com.late4dtrain.dinners";
    route66.AddDinnerSubscriptions();

    route66.UseRabbitMq(builder.Configuration.GetConnectionString("RabbitMq")
                        ?? throw new InvalidOperationException(
                            "Set ConnectionStrings:RabbitMq, in appsettings.json or as ConnectionStrings__RabbitMq."),
        rabbitMq =>
        {
            rabbitMq.Send<OrderDinner>().To("order-dinner");
            rabbitMq.Send<ChaseDinner>().To("chase-dinner");

            rabbitMq.Receive<DinnerIsReady>().Endpoint(DinnerSubscriptions.Board)
                .WithHandler<DinnerIsReadyHandler>().RequireHandler().DurableRetry(DinnerSubscriptions.Board)
                .From("api-dinner-events").BoundTo("dinner-events", "dinner.ready");
            rabbitMq.Receive<DinnerIsReady>().Endpoint(DinnerSubscriptions.Notifications)
                .WithHandler<NotifyDinnerReadyHandler>().RequireHandler().DurableRetry(DinnerSubscriptions.Notifications)
                .From("api-dinner-notifications").BoundTo("dinner-events", "dinner.ready");
        }).EnsureCreated();

    route66.UseDirect(direct =>
    {
        direct.Receive<GetDinner>().WithHandler<GetDinnerHandler>();
        direct.Query<GetDinner>();
    });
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

app.MapControllers();

app.Run();
