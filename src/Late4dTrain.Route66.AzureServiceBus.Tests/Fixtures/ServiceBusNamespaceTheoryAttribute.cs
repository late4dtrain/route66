namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

// Namespace tests need a real Service Bus namespace (Standard tier or above, for topics), so they are skipped unless a
// connection string with the Manage claim is provided, e.g.
// ROUTE66_SERVICEBUS_CONNECTION_STRING=Endpoint=sb://<namespace>.servicebus.windows.net/;SharedAccessKeyName=…;SharedAccessKey=…
// Each test creates its own queues and topics and deletes them afterwards.
public sealed class ServiceBusNamespaceTheoryAttribute : TheoryAttribute
{
    public const string ConnectionStringVariable = "ROUTE66_SERVICEBUS_CONNECTION_STRING";

    public ServiceBusNamespaceTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionStringVariable)))
        {
            Skip = $"Set {ConnectionStringVariable} to run tests against a Service Bus namespace.";
        }
    }
}
