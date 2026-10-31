namespace Late4dTrain.Route66.DependencyInjection;

public sealed class DirectReceiveRouteBuilder
{
    private readonly Route66HandlerRegistration _registration;

    internal DirectReceiveRouteBuilder(Route66HandlerRegistration registration)
    {
        _registration = registration;
    }

    public DirectReceiveRouteBuilder WithHandler<THandler>() where THandler : class
    {
        _registration.WithHandler<THandler>();
        return this;
    }
}
