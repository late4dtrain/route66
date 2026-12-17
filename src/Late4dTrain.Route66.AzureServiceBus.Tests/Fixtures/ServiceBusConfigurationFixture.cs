using System.Text;
using Azure.Messaging.ServiceBus.Administration;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

public class ServiceBusConfigurationFixture
{
    // Well-formed but fake: the administration client is replaced and nothing is sent.
    private const string ConnectionString =
        "Endpoint=sb://route66-tests.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=cm91dGU2Ng==";

    private readonly InMemoryServiceBusAdministrationClient _namespace = new();
    private readonly ServiceCollection _services = new();
    private IConfiguration? _configuration;
    private ServiceProvider? _serviceProvider;
    private Action? _action;

    public void GivenAppSettingsWithServiceBusRoutes()
    {
        GivenAppSettings($$"""
            {
              "Route66": {
                "AzureServiceBus": {
                  "ConnectionString": "{{ConnectionString}}",
                  "MaxConcurrentMessages": 4,
                  "EnsureCreated": true,
                  "Send": [ { "MessageType": "com.late4dtrain.make_dinner", "Queue": "make-dinner" } ],
                  "Publish": [ { "MessageType": "com.late4dtrain.dinner_is_ready", "Topic": "dinner-events" } ],
                  "Receive": [
                    { "MessageType": "com.late4dtrain.make_dinner", "Queue": "make-dinner" },
                    { "MessageType": "com.late4dtrain.dinner_is_ready", "Topic": "dinner-events", "Subscription": "kitchen" }
                  ]
                }
              }
            }
            """);
    }

    public void GivenEnvironmentVariablesWithServiceBusRoutes()
    {
        var variables = new Dictionary<string, string>
        {
            ["Route66__AzureServiceBus__ConnectionString"] = ConnectionString,
            ["Route66__AzureServiceBus__EnsureCreated"] = "true",
            ["Route66__AzureServiceBus__Send__0__MessageType"] = "com.late4dtrain.make_dinner",
            ["Route66__AzureServiceBus__Send__0__Queue"] = "make-dinner",
            ["Route66__AzureServiceBus__Receive__0__MessageType"] = "com.late4dtrain.make_dinner",
            ["Route66__AzureServiceBus__Receive__0__Queue"] = "make-dinner"
        };

        // The prefix keeps them apart from every other test's.
        var prefix = $"ROUTE66_TEST_{Guid.NewGuid():N}_";
        foreach (var variable in variables)
        {
            Environment.SetEnvironmentVariable(prefix + variable.Key, variable.Value);
        }

        try
        {
            _configuration = new ConfigurationBuilder().AddEnvironmentVariables(prefix).Build().GetSection("Route66");
        }
        finally
        {
            foreach (var variable in variables)
            {
                Environment.SetEnvironmentVariable(prefix + variable.Key, null);
            }
        }
    }

    public void GivenReceiveRoute(string messageType, string? queue, string? topic, string? subscription)
    {
        _services.AddTransient<IQueryHandler<ServiceBusQueryFixture.GetMenu, IReadOnlyList<string>>, ServiceBusQueryFixture.GetMenuHandler>();
        var settings = new Dictionary<string, string?>
        {
            ["Route66:AzureServiceBus:ConnectionString"] = ConnectionString,
            ["Route66:AzureServiceBus:Receive:0:MessageType"] = messageType,
            ["Route66:AzureServiceBus:Receive:0:Queue"] = queue,
            ["Route66:AzureServiceBus:Receive:0:Topic"] = topic,
            ["Route66:AzureServiceBus:Receive:0:Subscription"] = subscription
        };
        _configuration = new ConfigurationBuilder().AddInMemoryCollection(settings.Where(pair => pair.Value is not null))
            .Build().GetSection("Route66");
    }

    public void GivenAppSettings(string json)
    {
        _configuration = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
            .Build()
            .GetSection("Route66");
    }

    // The prefix is set after UseAzureServiceBus on purpose: configured routes are only looked up once the callback ends.
    public void WhenRoute66IsAddedFromConfigurationWithARouteInCodeToo()
    {
        AddHandlersAndFakeNamespace();
        _services.AddRoute66(_configuration!, route66 =>
        {
            route66.UseAzureServiceBus(serviceBus => serviceBus.Send<CancelDinner>().To("cancel-dinner"));
            route66.MessageTypePrefix = "com.late4dtrain";
        });
        _serviceProvider = _services.BuildServiceProvider();
    }

    public void WhenAddingRoute66FromConfiguration()
    {
        AddHandlersAndFakeNamespace();
        _action = () => _services.AddRoute66(_configuration!, route66 =>
        {
            route66.MessageTypePrefix = "com.late4dtrain";
            route66.UseAzureServiceBus();
        });
    }

    public void WhenUseAzureServiceBusIsCalledWithoutAConnectionStringOrConfiguration()
    {
        _action = () => _services.AddRoute66(route66 => route66.UseAzureServiceBus());
    }

    public void ThenEnsureCreatedShouldCreateWhatTheConfiguredAndCodedRoutesUse()
    {
        _serviceProvider!.GetServices<IHostedService>().First().StartAsync(CancellationToken.None).GetAwaiter().GetResult();

        _namespace.Queues.ShouldBe(new[] { "make-dinner", "cancel-dinner" }, ignoreOrder: true);
        _namespace.Topics.ShouldBe(new[] { "dinner-events" }, ignoreOrder: true);
        _namespace.Subscriptions[("dinner-events", "kitchen")].ShouldHaveSingleItem().Filter.ShouldBeOfType<CorrelationRuleFilter>().ApplicationProperties.ShouldContainKeyAndValue("cloudEvents_type", "com.late4dtrain.dinner_is_ready");
    }

    public void ThenItShouldReceiveFrom(params string[] entityPaths)
    {
        _serviceProvider!.GetServices<ServiceBusReceiveLoop>().Select(receiveLoop => receiveLoop.EntityPath).ShouldBe(entityPaths, ignoreOrder: true);
    }

    public void ThenItShouldFailWith(string message)
    {
        _action.ShouldNotBeNull().ShouldThrow<InvalidOperationException>().Message.ShouldMatchMessage(message);
    }

    private void AddHandlersAndFakeNamespace()
    {
        _services.AddSingleton<ServiceBusAdministrationClientFactory>(new InMemoryNamespaceFactory(_namespace));
        _services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        _services.AddTransient<IEventHandler<DinnerIsReady>, DinnerIsReadyHandler>();
    }

    public sealed record MakeDinner(Guid DinnerId) : ICommand;

    public sealed record CancelDinner(Guid DinnerId) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        public Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    public sealed class DinnerIsReadyHandler : IEventHandler<DinnerIsReady>
    {
        public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryNamespaceFactory : ServiceBusAdministrationClientFactory
    {
        private readonly InMemoryServiceBusAdministrationClient _client;

        public InMemoryNamespaceFactory(InMemoryServiceBusAdministrationClient client)
        {
            _client = client;
        }

        public override ServiceBusAdministrationClient Create(string connectionString)
        {
            return _client;
        }
    }
}
