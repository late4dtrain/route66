using Late4dTrain.Route66.Messaging;
using Route66.Demo.ServiceBus.Api;
using Route66.Demo.ServiceBus.Api.DataStores;
using Route66.Demo.ServiceBus.Contracts;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

builder.Services.AddSingleton<IDinnerDataStore, InMemoryDinnerDataStore>();
builder.Services.AddControllers();
if (builder.Configuration["Route66Setup"] == "appsettings")
{
    builder.AddRoute66FromAppSettings();
}
else
{
    builder.AddRoute66InCode();
}

var app = builder.Build();

// Everything a request sends joins one conversation: the caller's X-Correlation-Id, or a new one. It goes with the
// messages to the kitchen and comes back with DinnerIsReady.
app.Use(async (context, next) =>
{
    var correlationId = context.Request.Headers["X-Correlation-Id"].FirstOrDefault() ?? Guid.NewGuid().ToString();
    context.Response.Headers["X-Correlation-Id"] = correlationId;

    using (MessageScope.BeginConversation(correlationId))
    {
        await next(context);
    }
});

app.MapControllers();

app.Run();
