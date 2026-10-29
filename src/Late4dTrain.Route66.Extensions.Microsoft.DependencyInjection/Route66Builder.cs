using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public class Route66Builder
{
    internal Route66Builder(IServiceCollection services)
    {
        Services = services;
    }

    public IServiceCollection Services { get; }
}
