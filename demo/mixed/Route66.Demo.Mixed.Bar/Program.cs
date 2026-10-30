using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.DependencyInjection;
using Route66.Demo.Mixed.Contracts;

var builder = Host.CreateApplicationBuilder(args);

// Keeps the console readable; see the in-process demo.
builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

builder.Services.AddSingleton<BarTally>();
builder.Services.AddTransient<ICommandHandler<OrderDrinks>, OrderDrinksHandler>();
builder.Services.AddTransient<IQueryHandler<GetDrinks, IReadOnlyList<Drink>>, GetDrinksHandler>();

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

        // A query: the answer goes back to whoever asked, through RabbitMQ's direct reply-to.
        rabbitMq.Receive<GetDrinks>().From("bar-queries");
    });

    if (builder.Environment.IsDevelopment())
    {
        rabbitMq.EnsureCreated();
    }
});

builder.Build().Run();

// Pours the drinks, and publishes DrinksAreReady once they're poured: the quorum queues bound to bar-events hold it
// until then.
public sealed class OrderDrinksHandler(BarTally tally, ILogger<OrderDrinksHandler> logger) : ICommandHandler<OrderDrinks>
{
    private static readonly TimeSpan PouringTime = TimeSpan.FromSeconds(2);

    public async Task HandleAsync(IMessageContext<OrderDrinks> context, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Pouring {Drink}; ready in {PouringTime}.", context.Message.Drink, PouringTime);
        tally.Poured(context.Message.Drink);

        await context.SchedulePublishAsync(new DrinksAreReady(context.Message.OrderId, context.Message.Drink), PouringTime, cancellationToken);
    }
}

// Answers GetDrinks from this process's tally, which the front of house can't see any other way.
public sealed class GetDrinksHandler(BarTally tally, ILogger<GetDrinksHandler> logger) : IQueryHandler<GetDrinks, IReadOnlyList<Drink>>
{
    public Task<IReadOnlyList<Drink>> HandleAsync(IQueryContext<GetDrinks> context, CancellationToken cancellationToken = default)
    {
        var drinks = tally.Drinks();
        logger.LogInformation("Telling the front of house about {Count} drinks.", drinks.Count);

        return Task.FromResult(drinks);
    }
}

// The drinks on offer, and how many of each the bar has poured. In memory, for the demo.
public sealed class BarTally
{
    private readonly Dictionary<string, int> _poured = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Negroni"] = 0, ["Spritz"] = 0, ["Lemonade"] = 0
    };

    public void Poured(string drink)
    {
        lock (_poured)
        {
            _poured[drink] = _poured.GetValueOrDefault(drink) + 1;
        }
    }

    public IReadOnlyList<Drink> Drinks()
    {
        lock (_poured)
        {
            return _poured.Select(drink => new Drink(drink.Key, drink.Value)).ToList();
        }
    }
}
