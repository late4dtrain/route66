using System;
using System.Collections.Generic;

namespace Late4dTrain.Route66.DependencyInjection;

internal class InProcessEventRoute
{
    public InProcessEventRoute(Type eventType, IReadOnlyCollection<Type> handlerServiceTypes)
    {
        EventType = eventType;
        HandlerServiceTypes = handlerServiceTypes;
    }

    public Type EventType { get; }
    public IReadOnlyCollection<Type> HandlerServiceTypes { get; }
}
