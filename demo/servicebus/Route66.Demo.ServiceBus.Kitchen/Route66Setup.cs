using Late4dTrain.Route66.DependencyInjection;
using Route66.Demo.ServiceBus.Contracts;

namespace Route66.Demo.ServiceBus.Kitchen;

// Two ways to set Route66 up, to the same effect. Program.cs uses the fluent API, InCode, unless the demo runs with
// Route66Setup=appsettings, as its "appsettings" launch profile does.
public static class Route66Setup
{
    public static void AddRoute66InCode(this HostApplicationBuilder builder)
    {
        var connectionString = builder.Configuration.GetConnectionString("ServiceBus")
            ?? throw new InvalidOperationException("Set ConnectionStrings:ServiceBus, for example as the environment variable ConnectionStrings__ServiceBus.");

        builder.Services.AddRoute66(route66 =>
        {
            route66.Source = new Uri("https://late4dtrain.com/demo/servicebus/kitchen");
            route66.MessageTypePrefix = "com.late4dtrain.dinners";

            // A redelivered message this kitchen has already handled is completed without cooking twice.
            route66.RememberHandledMessages(TimeSpan.FromHours(1));

            var serviceBus = route66.UseAzureServiceBus(connectionString, serviceBus =>
            {
                serviceBus.MaxConcurrentMessages = 4;
                serviceBus.Receive<OrderDinner>().From("order-dinner");
                serviceBus.Receive<ChaseDinner>().From("chase-dinner");
                serviceBus.Publish<DinnerIsReady>().To("dinner-events");
                serviceBus.Receive<DinnerIsReady>().From("dinner-events", "kitchen");
            });

            if (builder.Environment.IsDevelopment())
            {
                serviceBus.EnsureCreated();
            }
        });
    }

    // The same, read from the Route66 section of appsettings.json: the routes by their CloudEvents type names, and
    // EnsureCreated from appsettings.Development.json. The connection string is Route66:AzureServiceBus:ConnectionString.
    public static void AddRoute66FromAppSettings(this HostApplicationBuilder builder)
    {
        builder.Services.AddRoute66(builder.Configuration.GetSection("Route66"), route66 => route66.UseAzureServiceBus());
    }
}
