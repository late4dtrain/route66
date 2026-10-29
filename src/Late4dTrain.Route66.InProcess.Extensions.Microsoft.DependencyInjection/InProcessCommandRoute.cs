using System;

namespace Late4dTrain.Route66.DependencyInjection;

internal class InProcessCommandRoute
{
    public InProcessCommandRoute(Type commandType, Type handlerServiceType)
    {
        CommandType = commandType;
        HandlerServiceType = handlerServiceType;
    }

    public Type CommandType { get; }
    public Type HandlerServiceType { get; }
}
