using Late4dTrain.Route66.DependencyInjection;
using Route66.Demo.Mixed.Bar.DataStores;
using Route66.Demo.Mixed.Contracts;
using Route66.Demo.Mixed.Bar.Handlers;

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

builder.Services.AddSingleton<IBarDataStore, InMemoryBarDataStore>();
// Where RememberHandledMessages keeps the IDs of handled messages. In memory suits one instance; several would share
// Redis or SQL Server instead.
builder.Services.AddDistributedMemoryCache();

builder.Services.AddRoute66(route66 =>
{
    route66.Source = new Uri("https://late4dtrain.com/demo/mixed/bar");
    route66.MessageTypePrefix = "com.late4dtrain.restaurant";

    // Makes saga retries idempotent.
    route66.RememberHandledMessages(TimeSpan.FromHours(1));

    route66.UseRabbitMq(builder.Configuration.GetConnectionString("RabbitMq")
                        ?? throw new InvalidOperationException(
                            "Set ConnectionStrings:RabbitMq, in appsettings.json or as ConnectionStrings__RabbitMq."),
        rabbitMq =>
        {
            rabbitMq.Receive<OrderDrinks>().WithHandler<OrderDrinksHandler>().From("bar-orders");
            rabbitMq.Publish<DrinksAreReady>().To("bar-events", "drinks.ready");

            rabbitMq.Receive<GetDrinks>().WithHandler<GetDrinksHandler>().From("bar-queries");
        }).EnsureCreated();
});

builder.Build().Run();
