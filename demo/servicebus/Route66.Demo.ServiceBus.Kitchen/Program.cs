using Route66.Demo.ServiceBus.Contracts;
using Route66.Demo.ServiceBus.Kitchen;

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

// Where RememberHandledMessages keeps the IDs of handled messages. In memory suits one instance; several would share
// Redis or SQL Server instead.
builder.Services.AddDistributedMemoryCache();

if (builder.Configuration["Route66Setup"] == "appsettings")
{
    builder.AddRoute66FromAppSettings();
}
else
{
    builder.AddRoute66InCode();
}

builder.Build().Run();
