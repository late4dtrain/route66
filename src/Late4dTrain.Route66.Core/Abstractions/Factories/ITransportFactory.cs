using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Abstractions.Transport;

namespace Late4dTrain.Route66.Abstractions.Factories;

public interface ICommandTransportFactory
{
    ICommandTransport Create();
}

public interface IEventTransportFactory
{
    IEventTransport Create();
}

public interface IQueryTransportFactory
{
    IQueryTransport Create();
}
