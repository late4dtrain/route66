using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Abstractions.Factories;
using Late4dTrain.Route66.Abstractions.Routers;

namespace Late4dTrain.Route66.AzureServiceBus;

public class ServiceBusCommandTransport : ICommandTransport
{
    private readonly string _connectionString;
    private readonly string _queueName;
    private readonly string _identifier;
    private readonly IMessageSerializer _serializer;

    public ServiceBusCommandTransport(string connectionString, string queueName, string identifier,
        IMessageSerializer serializer)
    {
        _connectionString = connectionString;
        _queueName = queueName;
        _identifier = identifier;
        _serializer = serializer;
    }

    public async Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        await using ServiceBusClient client = new(_connectionString);
        var senderOptions = new ServiceBusSenderOptions
        {
            Identifier = _identifier
        };

        await using var sender = client.CreateSender(_queueName, senderOptions);
        var body = await _serializer.SerializeAsync(message, cancellationToken);
        var serviceBusMessage = new ServiceBusMessage(body);
        serviceBusMessage.SetTransportTypeProperty<TCommand>();

        await sender.SendMessageAsync(serviceBusMessage, cancellationToken);
    }
}

public class ServiceBusEventTransport : IEventTransport
{
    private readonly string _connectionString;
    private readonly string _topicName;
    private readonly string _identifier;
    private readonly IMessageSerializer _serializer;

    public ServiceBusEventTransport(string connectionString, string topicName, string identifier,
        IMessageSerializer serializer)
    {
        _connectionString = connectionString;
        _topicName = topicName;
        _identifier = identifier;
        _serializer = serializer;
    }

    public async Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        await using ServiceBusClient client = new(_connectionString);
        var senderOptions = new ServiceBusSenderOptions
        {
            Identifier = _identifier
        };

        await using var sender = client.CreateSender(_topicName, senderOptions);
        var body = await _serializer.SerializeAsync(message, cancellationToken);
        var serviceBusMessage = new ServiceBusMessage(body);
        serviceBusMessage.SetTransportTypeProperty<TEvent>();

        await sender.SendMessageAsync(serviceBusMessage, cancellationToken);
    }
}

public class ServiceBusCommandTransportFactory : ICommandTransportFactory
{
    private readonly string _connectionString;
    private readonly string _queueName;
    private readonly string _identifier;
    private readonly IMessageSerializer _serializer;

    public ServiceBusCommandTransportFactory(string connectionString, string queueName, string identifier, IMessageSerializer serializer)
    {
        _connectionString = connectionString;
        _queueName = queueName;
        _identifier = identifier;
        _serializer = serializer;
    }

    public ICommandTransport Create()
    {
        return new ServiceBusCommandTransport(_connectionString, _queueName, _identifier, _serializer);
    }
}

public class ServiceBusEventTransportFactory : IEventTransportFactory
{
    private readonly string _connectionString;
    private readonly string _topicName;
    private readonly string _identifier;
    private readonly IMessageSerializer _serializer;

    public ServiceBusEventTransportFactory(string connectionString, string topicName, string identifier, IMessageSerializer serializer)
    {
        _connectionString = connectionString;
        _topicName = topicName;
        _identifier = identifier;
        _serializer = serializer;
    }

    public IEventTransport Create()
    {
        return new ServiceBusEventTransport(_connectionString, _topicName, _identifier, _serializer);
    }
}

public static class ServiceBusTransportExtensions
{
    private const string Route66MessageType = "Route66MessageType";

    public static void SetTransportTypeProperty<T>(this ServiceBusMessage message)
    {
        message.ApplicationProperties[Route66MessageType] = typeof(T).GetTypeNameWithAssembly();
    }

    private static string GetTypeNameWithAssembly(this Type type)
    {
        return $"{type.FullName}, {type.Assembly.GetName().Name}";
    }
}

public class SystemTextJsonMessageSerializer : IMessageSerializer, IMessageDeserializer
{
    public async Task<string> SerializeAsync<T>(T message, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        await System.Text.Json.JsonSerializer.SerializeAsync(stream, message, cancellationToken: cancellationToken);
        stream.Position = 0;
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    public async Task<T> DeserializeAsync<T>(string message, CancellationToken cancellationToken)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(message);
        using var stream = new MemoryStream(bytes);
        var result = await System.Text.Json.JsonSerializer.DeserializeAsync<T>(stream, cancellationToken: cancellationToken);

        if (result == null)
        {
            throw new System.Text.Json.JsonException("Deserialization failed");
        }

        return result;
    }
}

public class ServiceBusRouter :
    IEventRouter,
    ICommandRouter
{
    private IDictionary<Type, ICommandTransportFactory> CommandRoutes { get; } = new Dictionary<Type, ICommandTransportFactory>();
    private IDictionary<Type, IEventTransportFactory> EventRoutes { get; } = new Dictionary<Type, IEventTransportFactory>();

    public void AddCommandRoute(Type commandType, ICommandTransportFactory transportFactory)
    {
        CommandRoutes[commandType] = transportFactory;
    }

    public void AddEventRoute(Type eventType, IEventTransportFactory transportFactory)
    {
        EventRoutes[eventType] = transportFactory;
    }

    public async Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        var commandType = typeof(TCommand);
        if (CommandRoutes.TryGetValue(commandType, out var transportFactory))
        {
            var transport = transportFactory.Create();
            await transport.SendAsync(message, cancellationToken);
        }
        else
        {
            throw new InvalidOperationException($"No route found for command type {commandType.FullName}");
        }
    }

    public void AddCommandRoute<TCommand>(ICommandTransportFactory transportFactory)
        where TCommand : ICommand
    {
        CommandRoutes[typeof(TCommand)] = transportFactory;
    }

    public async Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        var eventType = typeof(TEvent);
        if (EventRoutes.TryGetValue(eventType, out var transportFactory))
        {
            var transport = transportFactory.Create();
            await transport.PublishAsync(message, cancellationToken);
        }
        else
        {
            throw new InvalidOperationException($"No route found for event type {eventType.FullName}");
        }
    }

    public void AddEventRoute<TEvent>(IEventTransportFactory transportFactory)
        where TEvent : IEvent
    {
        EventRoutes[typeof(TEvent)] = transportFactory;
    }
}
