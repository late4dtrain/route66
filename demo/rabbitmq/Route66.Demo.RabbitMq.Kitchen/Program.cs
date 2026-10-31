using Late4dTrain.Route66.DependencyInjection;
using Route66.Demo.RabbitMq.Contracts;
using Route66.Demo.RabbitMq.Kitchen.Handlers;

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

// Where RememberHandledMessages keeps the IDs of handled messages. In memory suits one instance; several would share
// Redis or SQL Server instead.
builder.Services.AddDistributedMemoryCache();

builder.Services.AddRoute66(route66 =>
{
    route66.Source = new Uri("https://late4dtrain.com/demo/rabbitmq/kitchen");
    route66.MessageTypePrefix = "com.late4dtrain.dinners";

    // A redelivered message this kitchen has already handled is acknowledged without cooking twice.
    route66.RememberHandledMessages(TimeSpan.FromHours(1));

    route66.UseRabbitMq(builder.Configuration.GetConnectionString("RabbitMq")
                        ?? throw new InvalidOperationException(
                            "Set ConnectionStrings:RabbitMq, in appsettings.json or as ConnectionStrings__RabbitMq."),
        rabbitMq =>
        {
            rabbitMq.MaxConcurrentMessages = 4;
            rabbitMq.Receive<OrderDinner>().WithHandler<OrderDinnerHandler>().From("order-dinner");
            rabbitMq.Receive<ChaseDinner>().WithHandler<ChaseDinnerHandler>().From("chase-dinner");
            rabbitMq.Publish<DinnerIsReady>().To("dinner-events", "dinner.ready");

            // No BoundTo needed: the kitchen publishes DinnerIsReady itself, so EnsureCreated binds this queue to the
            // dinner-events exchange with dinner.ready.
            rabbitMq.Receive<DinnerIsReady>().WithHandler<DinnerIsReadyHandler>().From("kitchen-dinner-events");
        }).EnsureCreated();
});

builder.Build().Run();
