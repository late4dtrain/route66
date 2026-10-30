using System;

namespace Late4dTrain.Route66.DependencyInjection;

public class ServiceBusQueryRouteBuilder
{
    private readonly Type _queryType;
    private readonly Route66AzureServiceBusOptions _options;

    public ServiceBusQueryRouteBuilder(Type queryType, Route66AzureServiceBusOptions options)
    {
        _queryType = queryType;
        _options = options;
    }

    // The queue the application that answers the query receives it from.
    public void To(string queueName)
    {
        _options.QueryRoutes.Add(new ServiceBusQueryRoute(_queryType, queueName));
    }
}
