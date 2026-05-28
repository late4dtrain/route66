using Late4dTrain.Route66.DependencyInjection.Abstractions.Options;

namespace Late4dTrain.Route66;

public class Route66Options
{
    public Route66Options(IRoute66OptionsContext context)
    {
        Context = context;
    }

    public IRoute66OptionsContext? Context { get; }
}
