using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.DependencyInjection;
using Route66.Demo.RabbitMq.Contracts;
using Route66.Demo.RabbitMq.Kitchen;

var builder = Host.CreateApplicationBuilder(args);

// Keeps the console readable; see the in-process demo.
builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

builder.Services.AddTransient<ICommandHandler<OrderDinner>, OrderDinnerHandler>();
builder.Services.AddTransient<ICommandHandler<ChaseDinner>, ChaseDinnerHandler>();
builder.Services.AddTransient<IEventHandler<DinnerIsReady>, DinnerIsReadyHandler>();

// Where RememberHandledMessages keeps the IDs of handled messages. In memory suits one instance; several would share
// Redis or SQL Server instead.
builder.Services.AddDistributedMemoryCache();

var connectionString = builder.Configuration.GetConnectionString("RabbitMq")
    ?? throw new InvalidOperationException("Set ConnectionStrings:RabbitMq, in appsettings.json or as ConnectionStrings__RabbitMq.");

builder.Services.AddRoute66(route66 =>
{
    route66.Source = new Uri("https://late4dtrain.com/demo/rabbitmq/kitchen");
    route66.MessageTypePrefix = "com.late4dtrain.dinners";

    // A redelivered message this kitchen has already handled is acknowledged without cooking twice.
    route66.RememberHandledMessages(TimeSpan.FromHours(1));

    var rabbitMq = route66.UseRabbitMq(connectionString, rabbitMq =>
    {
        rabbitMq.MaxConcurrentMessages = 4;
        rabbitMq.Receive<OrderDinner>().From("order-dinner");
        rabbitMq.Receive<ChaseDinner>().From("chase-dinner");
        rabbitMq.Publish<DinnerIsReady>().To("dinner-events", "dinner.ready");

        // No BoundTo needed: the kitchen publishes DinnerIsReady itself, so EnsureCreated binds this queue to the
        // dinner-events exchange with dinner.ready.
        rabbitMq.Receive<DinnerIsReady>().From("kitchen-dinner-events");
    });

    if (builder.Environment.IsDevelopment())
    {
        rabbitMq.EnsureCreated();
    }
});

builder.Build().Run();
