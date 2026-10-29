using System;

namespace Late4dTrain.Route66.DependencyInjection;

public class ServiceBusCommandRouteBuilder
{
    private readonly Type _commandType;
    private readonly Route66AzureServiceBusOptions _options;

    public ServiceBusCommandRouteBuilder(Type commandType, Route66AzureServiceBusOptions options)
    {
        _commandType = commandType;
        _options = options;
    }

    public void To(string queueName)
    {
        _options.CommandRoutes.Add(new ServiceBusCommandRoute(_commandType, queueName));
    }
}
