using System.Text;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class Route66ConfigurationFixture
{
    private readonly ServiceCollection _services = new();
    private IConfiguration? _configuration;
    private ServiceProvider? _serviceProvider;
    private Type? _messageType;
    private Action? _action;

    public void GivenAnAppSettingsFile(string json)
    {
        _configuration = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
            .Build()
            .GetSection("Route66");
    }

    // As a container or a CI job would set them. The prefix keeps them apart from every other test's.
    public void GivenEnvironmentVariablesForTheSourceAndPrefix()
    {
        var variables = new[]
        {
            (Name: "Route66__Source", Value: "https://late4dtrain.com/kitchen"),
            (Name: "Route66__MessageTypePrefix", Value: "com.late4dtrain")
        };
        var prefix = $"ROUTE66_TEST_{Guid.NewGuid():N}_";
        foreach (var (name, value) in variables)
        {
            Environment.SetEnvironmentVariable(prefix + name, value);
        }

        try
        {
            _configuration = new ConfigurationBuilder().AddEnvironmentVariables(prefix).Build().GetSection("Route66");
        }
        finally
        {
            foreach (var (name, _) in variables)
            {
                Environment.SetEnvironmentVariable(prefix + name, null);
            }
        }
    }

    public void GivenAHandlerForPlaceOrder()
    {
        _services.AddTransient<ICommandHandler<PlaceOrder>, PlaceOrderHandler>();
    }

    public void WhenRoute66IsAddedFromTheConfiguration()
    {
        _services.AddSingleton<IDistributedCache>(new InMemoryDistributedCache());
        _services.AddRoute66(_configuration!);
        _serviceProvider = _services.BuildServiceProvider();
    }

    public void WhenAddingRoute66FromTheConfiguration()
    {
        _action = () => _services.AddRoute66(_configuration!);
    }

    public void WhenARouteNames(string messageTypeName)
    {
        _action = () => _services.AddRoute66(_configuration!, route66 =>
            route66.WhenConfigured(() => _messageType = route66.GetMessageType(messageTypeName, "Route66:Test:Send:0:MessageType")));
    }

    public void ThenMessagesShouldBeSentFrom(string source)
    {
        _serviceProvider!.GetRequiredService<MessageEnvelopeFactory>().Source.ShouldBe(source);
    }

    public void ThenMessageTypesShouldBeNamedWithThePrefix(string expectedName)
    {
        _serviceProvider!.GetRequiredService<MessageEnvelopeFactory>().TypeNames.Get(typeof(PlaceOrder)).ShouldBe(expectedName);
    }

    public void ThenHandledMessagesShouldBeRemembered()
    {
        _serviceProvider!.GetService<IHandledMessageStore>().ShouldNotBeNull();
    }

    public void ThenTheRouteShouldFind<TMessage>()
    {
        _action!();
        _messageType.ShouldBe(typeof(TMessage));
    }

    public void ThenItShouldFailWith(string message)
    {
        _action.ShouldNotBeNull().ShouldThrow<InvalidOperationException>().Message.ShouldMatchMessage(message);
    }

    public sealed record PlaceOrder(Guid OrderId) : ICommand;

    public sealed class PlaceOrderHandler : ICommandHandler<PlaceOrder>
    {
        public Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    // In this assembly but handled nowhere: found only through MessageTypeAssemblies.
    [MessageType("com.late4dtrain.billing.invoice_sent.v1")]
    public sealed record InvoiceSent(Guid InvoiceId) : IEvent;

    public static class Kitchen
    {
        [MessageType("com.late4dtrain.both.closed")]
        public sealed record Closed : IEvent;
    }

    public static class Till
    {
        [MessageType("com.late4dtrain.both.closed")]
        public sealed record Closed : IEvent;
    }
}
