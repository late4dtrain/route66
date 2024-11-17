using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Route66Console.Commands;
using Route66Console.Events;

var builder = Host.CreateDefaultBuilder(args)
    .ConfigureServices((context, services) =>
    {
        services.AddRoute66(options =>
        {
            options.UseAzureServiceBus("connectionString", options =>
            {
                options.Direct<MakeDinner>()
                    .To("make-dinner");

                options.Direct<DinnerIsReady>()
                     .To("dinner-is-ready");

                options.Handle<MakeDinner>()
                    .From("make-dinner");

                options.Handle<DinnerIsReady>()
                    .From("dinner-is-ready")
                    .With("subscriberName");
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
