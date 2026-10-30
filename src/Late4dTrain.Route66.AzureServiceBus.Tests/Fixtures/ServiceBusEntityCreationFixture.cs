using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

public class ServiceBusEntityCreationFixture
{
    // Well-formed but fake: the administration client is replaced, so nothing reaches the network.
    private const string ConnectionString =
        "Endpoint=sb://route66-tests.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=cm91dGU2Ng==";

    private const string DinnerIsReadyType = "com.late4dtrain.dinner_is_ready";
    private const string DinnerCancelledType = "com.late4dtrain.dinner_cancelled";

    private readonly InMemoryServiceBusAdministrationClient _namespace = new();
    private readonly InMemoryNamespaceFactory _administrationClients;
    private readonly ServiceCollection _services = new();
    private ServiceProvider? _serviceProvider;
    private string _ruleName = string.Empty;

    public ServiceBusEntityCreationFixture()
    {
        _administrationClients = new InMemoryNamespaceFactory(_namespace);
    }

    public void GivenAnApplicationThatSendsPublishesAndReceivesWithEnsureCreated()
    {
        AddApplication(builder => builder.EnsureCreated());
    }

    public void GivenAnApplicationThatCallsEnsureCreatedTwice()
    {
        AddApplication(builder => builder.EnsureCreated().EnsureCreated());
    }

    public void GivenAnApplicationWithoutEnsureCreated()
    {
        AddApplication(_ => { });
    }

    public void GivenItsQueuesTopicsAndSubscriptionsAlreadyExist()
    {
        _namespace.Queues.UnionWith(new[] { "make-dinner", "charge-card" });
        _namespace.Topics.UnionWith(new[] { "dinner-events", "booking-events" });
        _namespace.AddSubscription("dinner-events", "kitchen", ServiceBusModelFactory.RuleProperties(RuleProperties.DefaultRuleName, new TrueRuleFilter(), null));
        _namespace.AddSubscription("booking-events", "kitchen", ServiceBusModelFactory.RuleProperties(RuleProperties.DefaultRuleName, new TrueRuleFilter(), null));
    }

    public void GivenTheKitchenSubscriptionWasCreatedWhenOnlyDinnerIsReadyWasReceived()
    {
        _namespace.AddSubscription("dinner-events", "kitchen", ServiceBusModelFactory.RuleProperties(DinnerIsReadyType, TypeFilter(DinnerIsReadyType), null));
    }

    public void GivenTheKitchenSubscriptionHasARuleOfItsOwn()
    {
        _namespace.AddSubscription("dinner-events", "kitchen", ServiceBusModelFactory.RuleProperties("europe", new SqlRuleFilter("user.region = 'eu'"), null));
    }

    public void GivenAnotherInstanceCreatesEverythingMeanwhile()
    {
        _namespace.EverythingIsCreatedMeanwhile = true;
    }

    public void WhenTheApplicationStarts()
    {
        _serviceProvider = _services.BuildServiceProvider();

        // Only the first hosted service: the receive loops would try to reach the fake namespace.
        _serviceProvider.GetServices<IHostedService>().First().StartAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    public void WhenCreatingTheEntitiesWithoutAHost()
    {
        _serviceProvider = _services.BuildServiceProvider();
        _serviceProvider.EnsureServiceBusEntitiesCreatedAsync().GetAwaiter().GetResult();
    }

    public void WhenTheServiceProviderIsBuilt()
    {
        _serviceProvider = _services.BuildServiceProvider();
    }

    public void WhenNamingTheRuleFor(string messageTypeName)
    {
        _ruleName = ServiceBusEntityCreator.GetRuleName(messageTypeName);
    }

    public void ThenEveryQueueSentToOrReceivedFromShouldBeCreated()
    {
        _namespace.Queues.Should().BeEquivalentTo("make-dinner", "charge-card");
        _namespace.Created.Should().Contain(new[] { "queue make-dinner", "queue charge-card" });
    }

    public void ThenEveryTopicPublishedToOrReceivedFromShouldBeCreated()
    {
        _namespace.Topics.Should().BeEquivalentTo("dinner-events", "booking-events");
        _namespace.Created.Should().Contain(new[] { "topic dinner-events", "topic booking-events" });
    }

    public void ThenEachSubscriptionShouldSelectOnlyTheTypesReceivedFromIt()
    {
        _namespace.Subscriptions.Keys.Should().BeEquivalentTo(new[] { ("dinner-events", "kitchen"), ("booking-events", "kitchen") });
        SelectedTypes("dinner-events", "kitchen").Should().BeEquivalentTo(DinnerIsReadyType, DinnerCancelledType);
        SelectedTypes("booking-events", "kitchen").Should().BeEquivalentTo("com.late4dtrain.table_booked");
        _namespace.Subscriptions.Values.SelectMany(rules => rules).Should().NotContain(rule => rule.Name == RuleProperties.DefaultRuleName);
    }

    public void ThenTheAdministrationClientShouldUseTheConnectionString()
    {
        _administrationClients.ConnectionStrings.Should().AllBe(ConnectionString).And.NotBeEmpty();
    }

    public void ThenNothingShouldBeCreated()
    {
        _namespace.Created.Should().BeEmpty();
    }

    public void ThenTheDefaultRulesShouldBeKept()
    {
        _namespace.Subscriptions.Values.Should().AllSatisfy(rules =>
            rules.Should().ContainSingle().Which.Filter.Should().BeOfType<TrueRuleFilter>());
    }

    public void ThenOnlyARuleForDinnerCancelledShouldBeAdded()
    {
        _namespace.Created.Should().Equal($"rule {DinnerCancelledType} on dinner-events/kitchen");
        SelectedTypes("dinner-events", "kitchen").Should().BeEquivalentTo(DinnerIsReadyType, DinnerCancelledType);
    }

    public void ThenTheKitchenSubscriptionShouldKeepOnlyItsOwnRule()
    {
        _namespace.Subscriptions[("dinner-events", "kitchen")].Should().ContainSingle().Which.Name.Should().Be("europe");
    }

    public void ThenTheCreationShouldRunBeforeAnyOtherHostedService()
    {
        var hostedServices = _serviceProvider!.GetServices<IHostedService>().ToList();

        hostedServices.First().Should().BeOfType<ServiceBusEntityCreationHostedService>();
        hostedServices.OfType<ServiceBusEntityCreationHostedService>().Should().ContainSingle();
        hostedServices.OfType<ServiceBusReceiveHostedService>().Should().ContainSingle();
    }

    public void ThenNoCreationShouldBeRegistered()
    {
        _serviceProvider!.GetServices<IHostedService>().OfType<ServiceBusEntityCreationHostedService>().Should().BeEmpty();
    }

    public void ThenTheRuleNameShouldBe(string expected)
    {
        _ruleName.Should().Be(expected);
    }

    public void ThenTheRuleNameShouldBeAValidRuleNameEndingWithAHash(string expectedKeptEnd)
    {
        _ruleName.Length.Should().BeLessThanOrEqualTo(50);
        _ruleName.Should().MatchRegex("^[A-Za-z0-9][A-Za-z0-9._-]*-[0-9a-f]{8}$");
        _ruleName.Should().EndWith($"{expectedKeptEnd}-{_ruleName.Substring(_ruleName.Length - 8)}");
    }

    public void ThenTwoLongTypeNamesThatEndTheSameShouldGetDifferentRuleNames()
    {
        var sharedEnd = new string('x', 60);

        ServiceBusEntityCreator.GetRuleName("first." + sharedEnd).Should().NotBe(ServiceBusEntityCreator.GetRuleName("second." + sharedEnd));
    }

    private void AddApplication(Action<Route66AzureServiceBusBuilder> configureBuilder)
    {
        _services.AddSingleton<ServiceBusAdministrationClientFactory>(_administrationClients);
        _services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        _services.AddRoute66(route66Options =>
        {
            route66Options.MessageTypePrefix = "com.late4dtrain";
            configureBuilder(route66Options.UseAzureServiceBus(ConnectionString, serviceBus =>
            {
                serviceBus.Send<MakeDinner>().To("make-dinner");
                serviceBus.Receive<MakeDinner>().From("make-dinner");
                serviceBus.Send<ChargeCard>().To("charge-card");
                serviceBus.Publish<DinnerIsReady>().To("dinner-events");
                serviceBus.Receive<DinnerIsReady>().From("dinner-events", "kitchen");
                serviceBus.Receive<DinnerCancelled>().From("dinner-events", "kitchen");
                serviceBus.Receive<TableBooked>().From("booking-events", "kitchen");
            }));
        });
    }

    private IEnumerable<string> SelectedTypes(string topicName, string subscriptionName)
    {
        return _namespace.Subscriptions[(topicName, subscriptionName)].Select(rule =>
        {
            rule.Action.Should().BeNull();
            var filter = rule.Filter.Should().BeOfType<CorrelationRuleFilter>().Subject;
            filter.ApplicationProperties.Should().ContainSingle().Which.Key.Should().Be("cloudEvents_type");
            rule.Name.Should().Be((string)filter.ApplicationProperties["cloudEvents_type"]);

            return (string)filter.ApplicationProperties["cloudEvents_type"];
        });
    }

    private static CorrelationRuleFilter TypeFilter(string messageTypeName)
    {
        return new CorrelationRuleFilter { ApplicationProperties = { ["cloudEvents_type"] = messageTypeName } };
    }

    public sealed record MakeDinner(Guid DinnerId) : ICommand;

    public sealed record ChargeCard(Guid DinnerId) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    public sealed record DinnerCancelled(Guid DinnerId) : IEvent;

    public sealed record TableBooked(Guid TableId) : IEvent;

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        public Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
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

        public List<string> ConnectionStrings { get; } = new();

        public override ServiceBusAdministrationClient Create(string connectionString)
        {
            ConnectionStrings.Add(connectionString);
            return _client;
        }
    }
}
