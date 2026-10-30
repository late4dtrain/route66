using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.DependencyInjection;
using Route66.Demo.ServiceBus.Contracts;
using Route66.Demo.ServiceBus.Kitchen;

var builder = Host.CreateApplicationBuilder(args);

// Keeps the console readable; see the in-process demo.
builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

builder.Services.AddTransient<ICommandHandler<OrderDinner>, OrderDinnerHandler>();
builder.Services.AddTransient<ICommandHandler<ChaseDinner>, ChaseDinnerHandler>();
builder.Services.AddTransient<IEventHandler<DinnerIsReady>, DinnerIsReadyHandler>();

// Where RememberHandledMessagesFor, in appsettings.json, keeps the IDs of handled messages. In memory suits one
// instance; several would share Redis or SQL Server instead.
builder.Services.AddDistributedMemoryCache();

// Everything about Service Bus, routes included, is in the Route66 section of appsettings.json.
builder.Services.AddRoute66(builder.Configuration.GetSection("Route66"), route66 => route66.UseAzureServiceBus());

builder.Build().Run();
