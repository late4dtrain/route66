using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.AzureServiceBus;

// Creates the queues, topics and subscriptions an application uses when they don't exist yet, for development
// environments; EnsureCreated() calls it at startup. Needs the Manage claim. New entities get Service Bus's defaults.
// What exists is left alone, with one exception: a subscription whose rules all select message types the way this class
// creates them gets a rule for any received type it's missing, so receiving another type doesn't need it recreated.
public class ServiceBusEntityCreator
{
    private const string MessageTypeProperty = CloudEventAttributes.AmqpPrefix + CloudEventAttributes.Type;
    private const int MaxRuleNameLength = 50;

    private readonly ServiceBusAdministrationClient _administrationClient;
    private readonly ILogger _logger;

    public ServiceBusEntityCreator(ServiceBusAdministrationClient administrationClient, ILogger logger)
    {
        _administrationClient = administrationClient;
        _logger = logger;
    }

    public async Task EnsureQueueCreatedAsync(string queueName, CancellationToken cancellationToken = default)
    {
        if (await _administrationClient.QueueExistsAsync(queueName, cancellationToken))
        {
            return;
        }

        if (await IgnoreIfCreatedMeanwhileAsync(() => _administrationClient.CreateQueueAsync(queueName, cancellationToken)))
        {
            ServiceBusLog.QueueCreated(_logger, queueName);
        }
    }

    // The queue an application's answers come back to, which needs sessions: each instance of the application receives
    // its own. An existing queue without sessions can't be used, and fails here rather than on the first query.
    public async Task EnsureAnswerQueueCreatedAsync(string queueName, CancellationToken cancellationToken = default)
    {
        if (!await _administrationClient.QueueExistsAsync(queueName, cancellationToken)
            && await IgnoreIfCreatedMeanwhileAsync(() => _administrationClient.CreateQueueAsync(new CreateQueueOptions(queueName) { RequiresSession = true }, cancellationToken)))
        {
            ServiceBusLog.AnswerQueueCreated(_logger, queueName);
            return;
        }

        // A competing creator can win the race with different settings.
        QueueProperties queue = await _administrationClient.GetQueueAsync(queueName, cancellationToken);
        if (!queue.RequiresSession)
        {
            throw new InvalidOperationException(
                $"Queue {queueName} is the answer queue, but it doesn't have sessions, which answers need. Delete it to have it created again, or choose another AnswerQueue.");
        }
    }

    public async Task EnsureTopicCreatedAsync(string topicName, CancellationToken cancellationToken = default)
    {
        if (await _administrationClient.TopicExistsAsync(topicName, cancellationToken))
        {
            return;
        }

        if (await IgnoreIfCreatedMeanwhileAsync(() => _administrationClient.CreateTopicAsync(topicName, cancellationToken)))
        {
            ServiceBusLog.TopicCreated(_logger, topicName);
        }
    }

    // The topic has to exist. A new subscription gets one rule per message type, selecting it by its cloudEvents_type
    // application property, in place of the default rule that selects everything; other types published to the topic are
    // never copied to it. Without message types it keeps the default rule.
    public async Task EnsureSubscriptionCreatedAsync(
        string topicName,
        string subscriptionName,
        IReadOnlyCollection<string> messageTypeNames,
        CancellationToken cancellationToken = default)
    {
        if (!await _administrationClient.SubscriptionExistsAsync(topicName, subscriptionName, cancellationToken)
            && await IgnoreIfCreatedMeanwhileAsync(() => CreateSubscriptionAsync(topicName, subscriptionName, messageTypeNames, cancellationToken)))
        {
            ServiceBusLog.SubscriptionCreated(_logger, subscriptionName, topicName);
            return;
        }

        await AddMissingRulesAsync(topicName, subscriptionName, messageTypeNames, cancellationToken);
    }

    // Keep existing names stable. A valid type name can also be the generated name of a different type,
    // so EnsureRuleCreatedAsync verifies what an occupied name actually selects.
    internal static string GetRuleName(string messageTypeName)
    {
        if (messageTypeName.Length <= MaxRuleNameLength && IsValidRuleName(messageTypeName))
        {
            return messageTypeName;
        }

        var hash = TypeHash(messageTypeName, 4);
        var allowed = new string(messageTypeName.Select(character => IsAllowedInRuleName(character) ? character : '_').ToArray());
        var maxKeptLength = MaxRuleNameLength - hash.Length - 1;
        var kept = allowed.Substring(Math.Max(0, allowed.Length - maxKeptLength)).TrimStart('.', '-', '_');

        return kept.Length == 0 ? $"route66-{hash}" : $"{kept}-{hash}";
    }

    private static string TypeHash(string messageTypeName, int bytes)
    {
        using var sha256 = SHA256.Create();
        var hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(messageTypeName));
        return string.Concat(hash.Take(bytes).Select(hashByte => hashByte.ToString("x2")));
    }

    private async Task CreateSubscriptionAsync(string topicName, string subscriptionName, IReadOnlyCollection<string> messageTypeNames, CancellationToken cancellationToken)
    {
        var subscriptionOptions = new CreateSubscriptionOptions(topicName, subscriptionName);
        if (messageTypeNames.Count == 0)
        {
            await _administrationClient.CreateSubscriptionAsync(subscriptionOptions, cancellationToken);
            return;
        }

        // The first rule replaces the default rule as the subscription is created, so it never selects everything.
        var firstType = messageTypeNames.First();
        var firstRule = new CreateRuleOptions(GetRuleName(firstType), CreateFilter(firstType));
        await _administrationClient.CreateSubscriptionAsync(subscriptionOptions, firstRule, cancellationToken);
        foreach (var messageTypeName in messageTypeNames.Skip(1))
        {
            await EnsureRuleCreatedAsync(topicName, subscriptionName, messageTypeName, cancellationToken);
        }
    }

    // Only for a subscription whose rules all select message types, as this class creates them. Any other rule, such as
    // the default rule or a filter of the application's own, means the subscription is managed some other way.
    private async Task AddMissingRulesAsync(string topicName, string subscriptionName, IReadOnlyCollection<string> messageTypeNames, CancellationToken cancellationToken)
    {
        var selectedMessageTypeNames = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var rule in _administrationClient.GetRulesAsync(topicName, subscriptionName, cancellationToken))
        {
            var selectedMessageTypeName = GetSelectedMessageTypeName(rule);
            if (selectedMessageTypeName is null)
            {
                return;
            }

            selectedMessageTypeNames.Add(selectedMessageTypeName);
        }

        foreach (var messageTypeName in messageTypeNames.Where(messageTypeName => !selectedMessageTypeNames.Contains(messageTypeName)))
        {
            if (await EnsureRuleCreatedAsync(topicName, subscriptionName, messageTypeName, cancellationToken))
            {
                ServiceBusLog.SubscriptionRuleAdded(_logger, messageTypeName, subscriptionName, topicName);
            }
        }
    }

    private async Task<bool> EnsureRuleCreatedAsync(string topicName, string subscriptionName, string messageTypeName, CancellationToken cancellationToken)
    {
        var ruleName = GetRuleName(messageTypeName);
        for (var attempt = 0; ; attempt++)
        {
            var options = new CreateRuleOptions(ruleName, CreateFilter(messageTypeName));
            if (await IgnoreIfCreatedMeanwhileAsync(() => _administrationClient.CreateRuleAsync(topicName, subscriptionName, options, cancellationToken)))
            {
                return true;
            }

            RuleProperties existing = await _administrationClient.GetRuleAsync(topicName, subscriptionName, ruleName, cancellationToken);
            var selectedType = GetSelectedMessageTypeName(existing);
            if (selectedType == messageTypeName)
            {
                return false;
            }

            // Leave custom rules alone. For a different type rule, try one stable alternate name so
            // concurrent instances pick the same rule without overwriting each other's filters.
            if (selectedType is null || attempt != 0)
            {
                throw new InvalidOperationException(
                    $"Rule '{ruleName}' on subscription '{subscriptionName}' of topic '{topicName}' already exists with a different filter or action. Cannot add a rule for '{messageTypeName}'.");
            }

            ruleName = $"route66-{TypeHash(messageTypeName, 20)}";
        }
    }

    // A correlation filter rather than a SQL filter: Service Bus evaluates them far more cheaply.
    private static CorrelationRuleFilter CreateFilter(string messageTypeName)
    {
        return new CorrelationRuleFilter { ApplicationProperties = { [MessageTypeProperty] = messageTypeName } };
    }

    private static string? GetSelectedMessageTypeName(RuleProperties rule)
    {
        if (rule.Action is null
            && rule.Filter is CorrelationRuleFilter filter
            && filter.ApplicationProperties.TryGetValue(MessageTypeProperty, out var value)
            && value is string messageTypeName
            && filter.Equals(CreateFilter(messageTypeName)))
        {
            return messageTypeName;
        }

        return null;
    }

    // Another instance of the application may create the same entity at the same time. Returns whether this call created it.
    private static async Task<bool> IgnoreIfCreatedMeanwhileAsync(Func<Task> create)
    {
        try
        {
            await create();
            return true;
        }
        catch (ServiceBusException exception) when (exception.Reason == ServiceBusFailureReason.MessagingEntityAlreadyExists)
        {
            return false;
        }
    }

    private static bool IsValidRuleName(string name)
    {
        return name.Length > 0
            && IsLetterOrDigit(name[0])
            && IsLetterOrDigit(name[name.Length - 1])
            && name.All(IsAllowedInRuleName);
    }

    private static bool IsAllowedInRuleName(char character)
    {
        return IsLetterOrDigit(character) || character is '.' or '-' or '_';
    }

    private static bool IsLetterOrDigit(char character)
    {
        return character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';
    }
}
