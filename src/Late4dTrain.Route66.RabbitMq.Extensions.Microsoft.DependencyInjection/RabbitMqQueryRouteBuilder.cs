using System;

namespace Late4dTrain.Route66.DependencyInjection;

public class RabbitMqQueryRouteBuilder
{
    private readonly Type _queryType;
    private readonly Route66RabbitMqOptions _options;

    public RabbitMqQueryRouteBuilder(Type queryType, Route66RabbitMqOptions options)
    {
        _queryType = queryType;
        _options = options;
    }

    // The queue the application that answers the query receives it from.
    public void To(string queueName)
    {
        _options.QueryRoutes.Add(new RabbitMqQueryRoute(_queryType, queueName));
    }
}
