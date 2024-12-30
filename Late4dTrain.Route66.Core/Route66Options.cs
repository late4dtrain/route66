using Late4dTrain.Route66.DependencyInjection.Abstractions.Options;

namespace Late4dTrain.Route66;

public class Route66Options
{
    [Obsolete]
    public Route66Options(IRoute66OptionsContext context)
    {
        Context = context;
    }

    public Route66Options()
    {
        Contexts = new List<IRoute66OptionsContext>();
    }

    [Obsolete]
    public IRoute66OptionsContext? Context { get; }

    public List<IRoute66OptionsContext> Contexts { get; set; }
}
