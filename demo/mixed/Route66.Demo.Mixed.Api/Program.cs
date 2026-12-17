using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Route66.Demo.Mixed.Api;
using Route66.Demo.Mixed.Api.DataStores;
using Route66.Demo.Mixed.Api.Handlers;
using Route66.Demo.Mixed.Api.Sagas;
using Route66.Demo.Mixed.Contracts;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

builder.Services.AddSingleton<IOrderDataStore, InMemoryOrderDataStore>();
builder.Services.AddControllers();

builder.Services.AddRoute66(route66 =>
{
    route66.Source = new Uri("https://late4dtrain.com/demo/mixed/api");
    route66.MessageTypePrefix = "com.late4dtrain.restaurant";

    route66.UseDirect(direct =>
    {
        direct.Receive<TakeOrder>().WithHandler<TakeOrderHandler>();
        direct.Receive<OrderTaken>().WithHandler<OrderBoardProjection>();
        direct.Receive<TableServed>().WithHandler<OrderBoardProjection>();
        direct.Receive<GetOrder>().WithHandler<GetOrderHandler>();

        direct.Send<TakeOrder>();
        direct.Publish<OrderTaken>();
        direct.Publish<TableServed>();
        direct.Query<GetOrder>();
    });

    route66.UseAzureServiceBus(builder.Configuration.GetConnectionString("ServiceBus")
                               ?? throw new InvalidOperationException(
                                   "Set ConnectionStrings:ServiceBus, for example as the environment variable ConnectionStrings__ServiceBus."),
        serviceBus =>
        {
            serviceBus.Send<OrderDinner>().To("kitchen-orders");
            serviceBus.Receive<DinnerIsReady>().WithHandler<OrderBoardProjection>()
                .From("kitchen-events", "front-of-house");

            serviceBus.AnswerQueue = "front-of-house-answers";
            serviceBus.QueryTimeout = TimeSpan.FromSeconds(5);
            serviceBus.Query<GetDishes>().To("kitchen-queries");
        }).EnsureCreated();

    route66.UseRabbitMq(builder.Configuration.GetConnectionString("RabbitMq")
                        ?? throw new InvalidOperationException(
                            "Set ConnectionStrings:RabbitMq, in appsettings.json or as ConnectionStrings__RabbitMq."),
        rabbitMq =>
        {
            rabbitMq.Send<OrderDrinks>().To("bar-orders");
            rabbitMq.Receive<DrinksAreReady>().WithHandler<OrderBoardProjection>().From("front-of-house")
                .BoundTo("bar-events", "drinks.ready");

            rabbitMq.QueryTimeout = TimeSpan.FromSeconds(5);
            rabbitMq.Query<GetDrinks>().To("bar-queries");
        }).EnsureCreated();

    route66.UseSagas(sagas =>
    {
        sagas.UseInMemoryStore();
        sagas.UnsentMessageResendInterval = TimeSpan.FromSeconds(5);
        sagas.Add<TableSaga, TableSagaState>()
            .Named(TableSaga.Name)
            .StartsWith<OrderTaken>(message => message.OrderId)
            .ContinuesWith<DrinksAreReady>(message => message.OrderId)
            .ContinuesWith<DinnerIsReady>(message => message.OrderId);
    });
});

builder.Services.AddRoute66Operations("restaurant", options =>
{
    options.UnnamedReceiver("bar", "front-of-house");
    options.UnnamedReceiver("kitchen", "kitchen-events/Subscriptions/front-of-house");
    options.Worker("saga-resender", "sagas");
    options.Work("saga-pending", "sagas", dueWarning: TimeSpan.FromMinutes(1));
    options.PollInterval = TimeSpan.FromSeconds(2);
    options.ProbeTimeout = TimeSpan.FromSeconds(1);
    options.RecoveryGrace = TimeSpan.FromSeconds(10);
    options.StaleAfter = TimeSpan.FromSeconds(15);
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

app.MapControllers();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = check => check.Tags.Contains("live") });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });

app.Run();
