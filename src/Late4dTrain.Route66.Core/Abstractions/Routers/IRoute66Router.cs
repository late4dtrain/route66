namespace Late4dTrain.Route66.Abstractions.Routers;

// Sends commands, publishes events and runs queries, each through the transport its type is routed to. Not called
// IRouter, which would clash with ASP.NET Core's Microsoft.AspNetCore.Routing.IRouter in every web project.
public interface IRoute66Router : ICommandRouter, IEventRouter, IQueryRouter
{
}
