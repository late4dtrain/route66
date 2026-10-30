using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.DependencyInjection;
using Route66.Demo.Mixed.Contracts;

var builder = Host.CreateApplicationBuilder(args);

// Keeps the console readable; see the in-process demo.
builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

builder.Services.AddSingleton<Larder>();
builder.Services.AddTransient<ICommandHandler<OrderDinner>, OrderDinnerHandler>();
builder.Services.AddTransient<IQueryHandler<GetDishes, IReadOnlyList<Dish>>, GetDishesHandler>();

// Where RememberHandledMessages keeps the IDs of handled messages. In memory suits one instance; several would share
// Redis or SQL Server instead.
builder.Services.AddDistributedMemoryCache();

var connectionString = builder.Configuration.GetConnectionString("ServiceBus")
    ?? throw new InvalidOperationException("Set ConnectionStrings:ServiceBus, for example as the environment variable ConnectionStrings__ServiceBus.");

// The kitchen only speaks Service Bus.
builder.Services.AddRoute66(route66 =>
{
    route66.Source = new Uri("https://late4dtrain.com/demo/mixed/kitchen");
    route66.MessageTypePrefix = "com.late4dtrain.restaurant";

    // The front of house's table saga sends its orders again until it has sent them all, so the kitchen remembers what
    // it has handled, and acknowledges a repeat without cooking twice.
    route66.RememberHandledMessages(TimeSpan.FromHours(1));

    var serviceBus = route66.UseAzureServiceBus(connectionString, serviceBus =>
    {
        serviceBus.Receive<OrderDinner>().From("kitchen-orders");
        serviceBus.Publish<DinnerIsReady>().To("kitchen-events");

        // A query: the answer goes back to the asker's session of its answer queue.
        serviceBus.Receive<GetDishes>().From("kitchen-queries");
    });

    if (builder.Environment.IsDevelopment())
    {
        serviceBus.EnsureCreated();
    }
});

builder.Build().Run();

// Cooks the dinner, and publishes DinnerIsReady once it's done: Service Bus holds it until then.
public sealed class OrderDinnerHandler(Larder larder, ILogger<OrderDinnerHandler> logger) : ICommandHandler<OrderDinner>
{
    private static readonly TimeSpan CookingTime = TimeSpan.FromSeconds(5);

    public async Task HandleAsync(IMessageContext<OrderDinner> context, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Cooking {Dish}; ready in {CookingTime}.", context.Message.Dish, CookingTime);
        larder.Use(context.Message.Dish);

        await context.SchedulePublishAsync(new DinnerIsReady(context.Message.OrderId, context.Message.Dish), CookingTime, cancellationToken);
    }
}

// Answers GetDishes from this process's larder, which the front of house can't see any other way.
public sealed class GetDishesHandler(Larder larder, ILogger<GetDishesHandler> logger) : IQueryHandler<GetDishes, IReadOnlyList<Dish>>
{
    public Task<IReadOnlyList<Dish>> HandleAsync(IQueryContext<GetDishes> context, CancellationToken cancellationToken = default)
    {
        var dishes = larder.Dishes();
        logger.LogInformation("Telling the front of house about {Count} dishes.", dishes.Count);

        return Task.FromResult(dishes);
    }
}

// The dishes on offer, and the portions of each left tonight. In memory, for the demo.
public sealed class Larder
{
    private readonly Dictionary<string, int> _portionsLeft = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Risotto"] = 10, ["Lasagne"] = 8, ["Ramen"] = 12
    };

    public void Use(string dish)
    {
        lock (_portionsLeft)
        {
            if (_portionsLeft.TryGetValue(dish, out var portions) && portions > 0)
            {
                _portionsLeft[dish] = portions - 1;
            }
        }
    }

    public IReadOnlyList<Dish> Dishes()
    {
        lock (_portionsLeft)
        {
            return _portionsLeft.Select(dish => new Dish(dish.Key, dish.Value)).ToList();
        }
    }
}
