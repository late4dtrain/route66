namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

// Partial live settings are errors. Skip only when no profile was supplied.
public sealed class ServiceBusNamespaceTheoryAttribute : TheoryAttribute
{
    public const string ConnectionStringVariable = "ROUTE66_SERVICEBUS_CONNECTION_STRING";

    public ServiceBusNamespaceTheoryAttribute()
    {
        if (!ServiceBusTestSettings.Configured(Environment.GetEnvironmentVariable))
        {
            Skip = $"Use the live launcher or set {ConnectionStringVariable} to run namespace tests.";
        }
    }
}
