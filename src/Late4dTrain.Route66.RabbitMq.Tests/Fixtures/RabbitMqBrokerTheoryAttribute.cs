namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

// Broker tests need a real RabbitMQ, so they are skipped unless a connection string is provided, e.g.
// ROUTE66_RABBITMQ_CONNECTION_STRING=amqp://user:password@localhost:5672/
public sealed class RabbitMqBrokerTheoryAttribute : TheoryAttribute
{
    public const string ConnectionStringVariable = "ROUTE66_RABBITMQ_CONNECTION_STRING";

    public RabbitMqBrokerTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionStringVariable)))
        {
            Skip = $"Set {ConnectionStringVariable} to run tests against a RabbitMQ broker.";
        }
    }
}
