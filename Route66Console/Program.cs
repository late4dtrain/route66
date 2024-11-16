using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateDefaultBuilder(args)
    .ConfigureServices((context, services) =>
    {
        services.AddRoute66(options =>
        {
            options.UseAzureServiceBus("connectionString");
        });
        // Register your dependencies here
        // services.AddTransient<IMyService, MyService>();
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
