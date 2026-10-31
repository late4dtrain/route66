namespace Late4dTrain.Route66.DependencyInjection;

public sealed class InProcessReceiveRouteBuilder
{
    private readonly Route66InProcessOptions _options;
    private readonly Route66HandlerRegistration _registration;

    internal InProcessReceiveRouteBuilder(Route66InProcessOptions options, Route66HandlerRegistration registration)
    {
        _options = options;
        _registration = registration;
    }

    public InProcessReceiveRouteBuilder WithHandler<THandler>() where THandler : class
    {
        _registration.WithHandler<THandler>();
        return this;
    }

    // Routes this message locally. Any handler declared above is added to DI when AddRoute66 finishes configuration.
    public void FromLocal()
    {
        _registration.Complete();
        _options.AddLocalRoute(_registration.MessageType);
    }
}
