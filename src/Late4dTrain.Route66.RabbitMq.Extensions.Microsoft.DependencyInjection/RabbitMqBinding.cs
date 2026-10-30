namespace Late4dTrain.Route66.DependencyInjection;

internal class RabbitMqBinding
{
    public RabbitMqBinding(string exchangeName, string bindingKey)
    {
        ExchangeName = exchangeName;
        BindingKey = bindingKey;
    }

    public string ExchangeName { get; }
    public string BindingKey { get; }
}
