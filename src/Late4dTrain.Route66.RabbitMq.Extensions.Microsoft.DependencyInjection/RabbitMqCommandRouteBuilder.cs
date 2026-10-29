using System;

namespace Late4dTrain.Route66.DependencyInjection;

public class RabbitMqCommandRouteBuilder
{
    private readonly Type _commandType;
    private readonly Route66RabbitMqOptions _options;

    public RabbitMqCommandRouteBuilder(Type commandType, Route66RabbitMqOptions options)
    {
        _commandType = commandType;
        _options = options;
    }

    public void To(string queueName)
    {
        _options.CommandRoutes.Add(new RabbitMqCommandRoute(_commandType, queueName));
    }
}
