using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.ServiceBus.Contracts;
using Route66.Demo.ServiceBus.Kitchen;

var builder = Host.CreateApplicationBuilder(args);

// Keeps the console readable; see the in-process demo.
builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

builder.Services.AddTransient<ICommandHandler<OrderDinner>, OrderDinnerHandler>();
builder.Services.AddTransient<ICommandHandler<ChaseDinner>, ChaseDinnerHandler>();
builder.Services.AddTransient<IEventHandler<DinnerIsReady>, DinnerIsReadyHandler>();

// Where RememberHandledMessages keeps the IDs of handled messages. In memory suits one instance; several would share
// Redis or SQL Server instead.
builder.Services.AddDistributedMemoryCache();

// The fluent API, or the same set-up from appsettings.json; see Route66Setup.cs.
if (builder.Configuration["Route66Setup"] == "appsettings")
{
    builder.AddRoute66FromAppSettings();
}
else
{
    builder.AddRoute66InCode();
}

builder.Build().Run();
