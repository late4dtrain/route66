using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Route66Console.Commands;
using Route66Console.Events;

var builder = Host.CreateDefaultBuilder(args)
    .ConfigureServices((context, services) =>
    {
        services.AddRoute66(route66Options =>
        {
            route66Options.Source = new Uri("https://late4dtrain.com/route66-console");

            route66Options.UseAzureServiceBus("connectionString", azureServiceBusOptions =>
            {
                azureServiceBusOptions.Send<MakeDinner>().To("make-dinner");

                azureServiceBusOptions.Publish<DinnerIsReady>().To("dinner-is-ready");
            });
        });
    });

var host = builder.Build();

using var serviceScope = host.Services.CreateScope();
{
    var serviceProvider = serviceScope.ServiceProvider;

    try
    {
        // Resolve your services here
        // var myService = services.GetRequiredService<IMyService>();
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Error occurred: {ex.Message}");
    }
}

await host.RunAsync();


