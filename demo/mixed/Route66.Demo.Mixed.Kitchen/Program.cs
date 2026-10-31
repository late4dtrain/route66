using Late4dTrain.Route66.DependencyInjection;
using Route66.Demo.Mixed.Kitchen.DataStores;
using Route66.Demo.Mixed.Contracts;
using Route66.Demo.Mixed.Kitchen.Handlers;

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

builder.Services.AddSingleton<ILarderDataStore, InMemoryLarderDataStore>();
// Where RememberHandledMessages keeps the IDs of handled messages. In memory suits one instance; several would share
// Redis or SQL Server instead.
builder.Services.AddDistributedMemoryCache();

builder.Services.AddRoute66(route66 =>
{
    route66.Source = new Uri("https://late4dtrain.com/demo/mixed/kitchen");
    route66.MessageTypePrefix = "com.late4dtrain.restaurant";

    // Makes saga retries idempotent.
    route66.RememberHandledMessages(TimeSpan.FromHours(1));

    route66.UseAzureServiceBus(builder.Configuration.GetConnectionString("ServiceBus")
                               ?? throw new InvalidOperationException(
                                   "Set ConnectionStrings:ServiceBus, for example as the environment variable ConnectionStrings__ServiceBus."),
        serviceBus =>
        {
            serviceBus.Receive<OrderDinner>().WithHandler<OrderDinnerHandler>().From("kitchen-orders");
            serviceBus.Publish<DinnerIsReady>().To("kitchen-events");

            serviceBus.Receive<GetDishes>().WithHandler<GetDishesHandler>().From("kitchen-queries");
        }).EnsureCreated();
});

builder.Build().Run();
