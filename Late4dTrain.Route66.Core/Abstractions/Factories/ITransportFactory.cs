using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Abstractions.Transport;

namespace Late4dTrain.Route66.Abstractions.Factories;

public interface ICommandTransportFactory
{
    ICommandTransport Create(string connectionString, string queueName, string identifier, IMessageSerializer serializer);
}

public interface IEventTransportFactory
{
    IEventTransport Create(string connectionString, string topicName, string identifier, IMessageSerializer serializer);
}
