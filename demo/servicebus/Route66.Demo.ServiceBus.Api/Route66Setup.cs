using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.DependencyInjection;
using Route66.Demo.ServiceBus.Contracts;
using Route66.Demo.ServiceBus.Api.Handlers;

namespace Route66.Demo.ServiceBus.Api;

// Two ways to set Route66 up, to the same effect. Program.cs uses the fluent API, InCode, unless the demo runs with
// Route66Setup=appsettings, as its "appsettings" launch profile does.
public static class Route66Setup
{
    public static void AddRoute66InCode(this WebApplicationBuilder builder)
    {
        builder.Services.AddRoute66(route66 =>
        {
            route66.Source = new Uri("https://late4dtrain.com/demo/servicebus/api");
            route66.MessageTypePrefix = "com.late4dtrain.dinners";
            route66.AddDinnerSubscriptions();

            route66.UseAzureServiceBus(builder.Configuration.GetConnectionString("ServiceBus")
                                       ?? throw new InvalidOperationException(
                                           "Set ConnectionStrings:ServiceBus, for example as the environment variable ConnectionStrings__ServiceBus."),
                serviceBus =>
                {
                    serviceBus.Send<OrderDinner>().To("order-dinner");
                    serviceBus.Send<ChaseDinner>().To("chase-dinner");
                    serviceBus.Receive<DinnerIsReady>().Endpoint(DinnerSubscriptions.Board)
                        .WithHandler<DinnerIsReadyHandler>().RequireHandler().DurableRetry(DinnerSubscriptions.Board)
                        .From("dinner-events", "api");
                    serviceBus.Receive<DinnerIsReady>().Endpoint(DinnerSubscriptions.Notifications)
                        .WithHandler<NotifyDinnerReadyHandler>().RequireHandler().DurableRetry(DinnerSubscriptions.Notifications)
                        .From("dinner-events", "api-notifications");
                }).EnsureCreated();

            // GetDinner is answered directly, here, beside the commands and events going over Service Bus.
            route66.UseDirect(direct =>
            {
                direct.Receive<GetDinner>().WithHandler<GetDinnerHandler>();
                direct.Query<GetDinner>();
            });
        });
    }

    // The same, read from the Route66 section of appsettings.json: the routes by their CloudEvents type names, and
    // EnsureCreated from appsettings.Development.json. The connection string is Route66:AzureServiceBus:ConnectionString.
    public static void AddRoute66FromAppSettings(this WebApplicationBuilder builder)
    {
        builder.Services.AddKeyedTransient<IEventHandler<DinnerIsReady>, DinnerIsReadyHandler>(DinnerSubscriptions.Board);
        builder.Services.AddKeyedTransient<IEventHandler<DinnerIsReady>, NotifyDinnerReadyHandler>(DinnerSubscriptions.Notifications);
        builder.Services.AddRoute66(builder.Configuration.GetSection("Route66"), route66 =>
        {
            route66.AddDinnerSubscriptions();
            route66.UseAzureServiceBus();
            route66.UseDirect(direct =>
            {
                direct.Receive<GetDinner>().WithHandler<GetDinnerHandler>();
                direct.Query<GetDinner>();
            });
        });
    }
}
