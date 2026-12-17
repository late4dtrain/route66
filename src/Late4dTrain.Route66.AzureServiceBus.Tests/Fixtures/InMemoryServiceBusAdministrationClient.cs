using System.Diagnostics.CodeAnalysis;
using Azure;
using Azure.Core;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

// Keeps queues, topics, subscriptions and their rules in memory instead of in a namespace, and records what was created.
// ServiceBusAdministrationClient supports this kind of subclass for testing.
public sealed class InMemoryServiceBusAdministrationClient : ServiceBusAdministrationClient
{
    private static readonly Response OkResponse = new EmptyResponse();

    public HashSet<string> Queues { get; } = new();
    public HashSet<string> SessionQueues { get; } = new();
    public HashSet<(string Topic, string Subscription)> SessionSubscriptions { get; } = new();
    public HashSet<string> Topics { get; } = new();
    public Dictionary<(string Topic, string Subscription), List<RuleProperties>> Subscriptions { get; } = new();
    public List<string> Created { get; } = new();

    // Behaves as if another instance of the application created each entity between the existence check and the create:
    // the entity is there afterwards, but not recorded as created by this one.
    public bool EverythingIsCreatedMeanwhile { get; set; }
    public bool CompetingCreatorEnablesSessions { get; set; } = true;
    public RuleProperties? RuleCreatedMeanwhile { get; set; }

    public void AddSubscription(string topicName, string subscriptionName, params RuleProperties[] rules)
    {
        Topics.Add(topicName);
        Subscriptions[(topicName, subscriptionName)] = rules.ToList();
    }

    public override Task<Response<bool>> QueueExistsAsync(string name, CancellationToken cancellationToken = default)
    {
        return Exists(Queues.Contains(name));
    }

    public override Task<Response<bool>> TopicExistsAsync(string name, CancellationToken cancellationToken = default)
    {
        return Exists(Topics.Contains(name));
    }

    public override Task<Response<bool>> SubscriptionExistsAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default)
    {
        return Exists(Subscriptions.ContainsKey((topicName, subscriptionName)));
    }

    public override Task<Response<QueueProperties>> CreateQueueAsync(string name, CancellationToken cancellationToken = default)
    {
        Queues.Add(name);
        RecordCreated($"queue {name}");
        return Task.FromResult(Response.FromValue<QueueProperties>(null!, OkResponse));
    }

    public override Task<Response<QueueProperties>> CreateQueueAsync(CreateQueueOptions options, CancellationToken cancellationToken = default)
    {
        Queues.Add(options.Name);
        if (options.RequiresSession && (!EverythingIsCreatedMeanwhile || CompetingCreatorEnablesSessions))
        {
            SessionQueues.Add(options.Name);
        }

        RecordCreated(options.RequiresSession ? $"queue {options.Name} with sessions" : $"queue {options.Name}");
        return Task.FromResult(Response.FromValue<QueueProperties>(null!, OkResponse));
    }

    public override Task<Response<QueueProperties>> GetQueueAsync(string name, CancellationToken cancellationToken = default)
    {
        var queue = ServiceBusModelFactory.QueueProperties(
            name, TimeSpan.FromMinutes(1), 1024, false, SessionQueues.Contains(name), TimeSpan.MaxValue, TimeSpan.MaxValue, false,
            TimeSpan.FromMinutes(10), 10, true, EntityStatus.Active, null, null, string.Empty, false);

        return Task.FromResult(Response.FromValue(queue, OkResponse));
    }

    public override Task<Response<TopicProperties>> CreateTopicAsync(string name, CancellationToken cancellationToken = default)
    {
        Topics.Add(name);
        RecordCreated($"topic {name}");
        return Task.FromResult(Response.FromValue<TopicProperties>(null!, OkResponse));
    }

    public override Task<Response<SubscriptionProperties>> GetSubscriptionAsync(string topicName, string subscriptionName,
        CancellationToken cancellationToken = default)
    {
        var subscription = ServiceBusModelFactory.SubscriptionProperties(topicName, subscriptionName,
            lockDuration: TimeSpan.FromMinutes(1), requiresSession: SessionSubscriptions.Contains((topicName, subscriptionName)),
            defaultMessageTimeToLive: TimeSpan.MaxValue, autoDeleteOnIdle: TimeSpan.MaxValue, maxDeliveryCount: 10, userMetadata: string.Empty);
        return Task.FromResult(Response.FromValue(subscription, OkResponse));
    }

    public override Task<Response<SubscriptionProperties>> CreateSubscriptionAsync(CreateSubscriptionOptions options, CancellationToken cancellationToken = default)
    {
        return CreateSubscription(options, ServiceBusModelFactory.RuleProperties(RuleProperties.DefaultRuleName, new TrueRuleFilter(), null));
    }

    public override Task<Response<SubscriptionProperties>> CreateSubscriptionAsync(CreateSubscriptionOptions options, CreateRuleOptions rule, CancellationToken cancellationToken = default)
    {
        return CreateSubscription(options, ToRuleProperties(rule));
    }

    public override Task<Response<RuleProperties>> CreateRuleAsync(string topicName, string subscriptionName, CreateRuleOptions options, CancellationToken cancellationToken = default)
    {
        var rules = Subscriptions[(topicName, subscriptionName)];
        if (RuleCreatedMeanwhile is { } competingRule)
        {
            rules.Add(competingRule);
            RuleCreatedMeanwhile = null;
        }

        if (rules.Any(existingRule => existingRule.Name == options.Name))
        {
            throw new ServiceBusException("The rule already exists.", ServiceBusFailureReason.MessagingEntityAlreadyExists);
        }

        var rule = ToRuleProperties(options);
        rules.Add(rule);
        RecordCreated($"rule {rule.Name} on {topicName}/{subscriptionName}");
        return Task.FromResult(Response.FromValue(rule, OkResponse));
    }

    public override Task<Response<RuleProperties>> GetRuleAsync(string topicName, string subscriptionName, string ruleName, CancellationToken cancellationToken = default)
    {
        var rule = Subscriptions[(topicName, subscriptionName)].Single(candidate => candidate.Name == ruleName);
        return Task.FromResult(Response.FromValue(rule, OkResponse));
    }

    public override AsyncPageable<RuleProperties> GetRulesAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default)
    {
        var page = Page<RuleProperties>.FromValues(Subscriptions[(topicName, subscriptionName)].ToList(), null, OkResponse);
        return AsyncPageable<RuleProperties>.FromPages(new[] { page });
    }

    private Task<Response<SubscriptionProperties>> CreateSubscription(CreateSubscriptionOptions options, RuleProperties rule)
    {
        if (options.RequiresSession && (!EverythingIsCreatedMeanwhile || CompetingCreatorEnablesSessions))
        {
            SessionSubscriptions.Add((options.TopicName, options.SubscriptionName));
        }
        Subscriptions[(options.TopicName, options.SubscriptionName)] = new List<RuleProperties> { rule };
        RecordCreated($"subscription {options.TopicName}/{options.SubscriptionName} with rule {rule.Name}");
        return Task.FromResult(Response.FromValue<SubscriptionProperties>(null!, OkResponse));
    }

    private void RecordCreated(string entity)
    {
        if (EverythingIsCreatedMeanwhile)
        {
            throw new ServiceBusException("The messaging entity already exists.", ServiceBusFailureReason.MessagingEntityAlreadyExists);
        }

        Created.Add(entity);
    }

    private static RuleProperties ToRuleProperties(CreateRuleOptions options)
    {
        return ServiceBusModelFactory.RuleProperties(options.Name, options.Filter, options.Action);
    }

    private static Task<Response<bool>> Exists(bool exists)
    {
        return Task.FromResult(Response.FromValue(exists, OkResponse));
    }

    private sealed class EmptyResponse : Response
    {
        public override int Status => 200;
        public override string ReasonPhrase => "OK";
        public override Stream? ContentStream { get; set; }
        public override string ClientRequestId { get; set; } = string.Empty;

        public override void Dispose()
        {
        }

        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value)
        {
            value = null;
            return false;
        }

        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
        {
            values = null;
            return false;
        }

        protected override bool ContainsHeader(string name)
        {
            return false;
        }

        protected override IEnumerable<HttpHeader> EnumerateHeaders()
        {
            return Array.Empty<HttpHeader>();
        }
    }
}
