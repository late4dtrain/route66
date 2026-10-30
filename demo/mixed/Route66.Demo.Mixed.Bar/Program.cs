using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.DependencyInjection;
using Route66.Demo.Mixed.Contracts;

var builder = Host.CreateApplicationBuilder(args);

// Keeps the console readable; see the in-process demo.
builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

builder.Services.AddTransient<ICommandHandler<OrderDrinks>, OrderDrinksHandler>();

// Where RememberHandledMessages keeps the IDs of handled messages. In memory suits one instance; several would share
// Redis or SQL Server instead.
builder.Services.AddDistributedMemoryCache();

var connectionString = builder.Configuration.GetConnectionString("RabbitMq")
    ?? throw new InvalidOperationException("Set ConnectionStrings:RabbitMq, in appsettings.json or as ConnectionStrings__RabbitMq.");

// The bar only speaks RabbitMQ.
builder.Services.AddRoute66(route66 =>
{
    route66.Source = new Uri("https://late4dtrain.com/demo/mixed/bar");
    route66.MessageTypePrefix = "com.late4dtrain.restaurant";

    // The front of house's table saga sends its orders again until it has sent them all, so the bar remembers what
    // it has handled, and acknowledges a repeat without pouring twice.
    route66.RememberHandledMessages(TimeSpan.FromHours(1));

    var rabbitMq = route66.UseRabbitMq(connectionString, rabbitMq =>
    {
        rabbitMq.Receive<OrderDrinks>().From("bar-orders");
        rabbitMq.Publish<DrinksAreReady>().To("bar-events", "drinks.ready");
    });

    if (builder.Environment.IsDevelopment())
    {
        rabbitMq.EnsureCreated();
    }
});

builder.Build().Run();

// Pours the drinks, and publishes DrinksAreReady once they're poured: the quorum queues bound to bar-events hold it
// until then.
public sealed class OrderDrinksHandler(ILogger<OrderDrinksHandler> logger) : ICommandHandler<OrderDrinks>
{
    private static readonly TimeSpan PouringTime = TimeSpan.FromSeconds(2);

    public async Task HandleAsync(IMessageContext<OrderDrinks> context, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Pouring {Drink}; ready in {PouringTime}.", context.Message.Drink, PouringTime);

        await context.SchedulePublishAsync(new DrinksAreReady(context.Message.OrderId, context.Message.Drink), PouringTime, cancellationToken);
    }
}
