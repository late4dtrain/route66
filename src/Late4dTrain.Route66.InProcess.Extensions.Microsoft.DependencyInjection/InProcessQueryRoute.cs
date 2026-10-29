using System;

namespace Late4dTrain.Route66.DependencyInjection;

internal class InProcessQueryRoute
{
    public InProcessQueryRoute(Type queryType, Type handlerServiceType)
    {
        QueryType = queryType;
        HandlerServiceType = handlerServiceType;
    }

    public Type QueryType { get; }
    public Type HandlerServiceType { get; }
}
