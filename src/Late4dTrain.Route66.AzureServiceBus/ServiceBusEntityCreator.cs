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
    private const string SubjectProperty = CloudEventAttributes.AmqpPrefix + "subject";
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
    public Task EnsureAnswerQueueCreatedAsync(string queueName, CancellationToken cancellationToken = default)
        => EnsureReceiverQueueAsync(queueName, useSessions: true, answer: true, cancellationToken);

    internal Task EnsureReceiverQueueCreatedAsync(string queueName, bool useSessions, CancellationToken cancellationToken)
        => EnsureReceiverQueueAsync(queueName, useSessions, answer: false, cancellationToken);

    private async Task EnsureReceiverQueueAsync(string queueName, bool useSessions, bool answer, CancellationToken cancellationToken)
    {
        if (!await _administrationClient.QueueExistsAsync(queueName, cancellationToken)
            && await IgnoreIfCreatedMeanwhileAsync(() => _administrationClient.CreateQueueAsync(new CreateQueueOptions(queueName) { RequiresSession = useSessions }, cancellationToken)))
        {
            if (answer) ServiceBusLog.AnswerQueueCreated(_logger, queueName);
            else ServiceBusLog.QueueCreated(_logger, queueName);
            return;
        }

        // A competing creator can win the race with different settings.
        QueueProperties queue = await _administrationClient.GetQueueAsync(queueName, cancellationToken);
        if (queue.RequiresSession != useSessions)
        {
            if (!useSessions) throw new InvalidOperationException($"Queue {queueName} has sessions enabled, but UseSessions is off for this receiver.");
            if (!answer) throw new InvalidOperationException($"Event queue {queueName} requires sessions.");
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
    public Task EnsureSubscriptionCreatedAsync(
        string topicName,
        string subscriptionName,
        IReadOnlyCollection<string> messageTypeNames,
        CancellationToken cancellationToken = default) =>
        EnsureSubscriptionCreatedAsync(topicName, subscriptionName, messageTypeNames.Select(name => (name, (string?)null)).ToList(),
            null, cancellationToken);

    internal async Task EnsureSubscriptionCreatedAsync(string topicName, string subscriptionName,
        IReadOnlyCollection<(string Type, string? Subject)> selections, bool? useSessions, CancellationToken cancellationToken)
    {
        if (!await _administrationClient.SubscriptionExistsAsync(topicName, subscriptionName, cancellationToken)
            && await IgnoreIfCreatedMeanwhileAsync(() => CreateSubscriptionAsync(topicName, subscriptionName, selections, useSessions ?? false, cancellationToken)))
        {
            ServiceBusLog.SubscriptionCreated(_logger, subscriptionName, topicName);
            return;
        }

        if (useSessions.HasValue)
        {
            SubscriptionProperties existing = await _administrationClient.GetSubscriptionAsync(topicName, subscriptionName, cancellationToken);
            if (existing.RequiresSession != useSessions.Value)
            {
                if (existing.RequiresSession)
                    throw new InvalidOperationException($"Subscription {subscriptionName} on {topicName} has sessions enabled, but UseSessions is off for this receiver.");
                throw new InvalidOperationException($"Event subscription {subscriptionName} on {topicName} requires sessions.");
            }
        }
        await AddMissingRulesAsync(topicName, subscriptionName, selections, cancellationToken);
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

    private static string RuleName((string Type, string? Subject) selection) => selection.Subject is null
        ? GetRuleName(selection.Type)
        : $"route66-{TypeHash(FormattableString.Invariant($"subject:{selection.Type.Length}:{selection.Type}:{selection.Subject}"), 20)}";

    private async Task CreateSubscriptionAsync(string topicName, string subscriptionName,
        IReadOnlyCollection<(string Type, string? Subject)> selections, bool useSessions, CancellationToken cancellationToken)
    {
        var subscriptionOptions = new CreateSubscriptionOptions(topicName, subscriptionName) { RequiresSession = useSessions };
        if (selections.Count == 0)
        {
            await _administrationClient.CreateSubscriptionAsync(subscriptionOptions, cancellationToken);
            return;
        }

        // Install the first rule with the subscription so the default wildcard never receives traffic.
        var first = selections.First();
        var firstRule = new CreateRuleOptions(RuleName(first), CreateFilter(first));
        await _administrationClient.CreateSubscriptionAsync(subscriptionOptions, firstRule, cancellationToken);
        foreach (var selection in selections.Skip(1))
        {
            await EnsureRuleCreatedAsync(topicName, subscriptionName, selection, cancellationToken);
        }
    }

    private async Task AddMissingRulesAsync(string topicName, string subscriptionName,
        IReadOnlyCollection<(string Type, string? Subject)> selections, CancellationToken cancellationToken)
    {
        var existing = new HashSet<(string Type, string? Subject)>();
        await foreach (var rule in _administrationClient.GetRulesAsync(topicName, subscriptionName, cancellationToken))
        {
            // A custom filter or action makes this an application-managed subscription.
            if (GetSelection(rule) is not { } selected) return;
            existing.Add(selected);
        }

        foreach (var selection in selections)
        {
            // Keep earlier type-only rules but also install each exact selection in the deployment manifest.
            if (existing.Contains(selection)) continue;
            if (await EnsureRuleCreatedAsync(topicName, subscriptionName, selection, cancellationToken))
            {
                ServiceBusLog.SubscriptionRuleAdded(_logger, selection.Type, subscriptionName, topicName);
            }
        }
    }

    private async Task<bool> EnsureRuleCreatedAsync(string topicName, string subscriptionName,
        (string Type, string? Subject) selection, CancellationToken cancellationToken)
    {
        var ruleName = RuleName(selection);
        for (var attempt = 0; ; attempt++)
        {
            var options = new CreateRuleOptions(ruleName, CreateFilter(selection));
            if (await IgnoreIfCreatedMeanwhileAsync(() => _administrationClient.CreateRuleAsync(topicName, subscriptionName, options, cancellationToken)))
            {
                return true;
            }

            RuleProperties existing = await _administrationClient.GetRuleAsync(topicName, subscriptionName, ruleName, cancellationToken);
            var selected = GetSelection(existing);
            if (selected == selection) return false;
            if (selected is null || attempt != 0 || selection.Subject is not null)
            {
                throw new InvalidOperationException(
                    $"Rule '{ruleName}' on subscription '{subscriptionName}' of topic '{topicName}' already exists with a different filter or action. Cannot add a rule for '{selection.Type}'.");
            }

            ruleName = $"route66-{TypeHash(selection.Type, 20)}";
        }
    }

    private static CorrelationRuleFilter CreateFilter((string Type, string? Subject) selection)
    {
        var filter = new CorrelationRuleFilter { ApplicationProperties = { [MessageTypeProperty] = selection.Type } };
        if (selection.Subject is not null) filter.ApplicationProperties[SubjectProperty] = selection.Subject;
        return filter;
    }

    private static (string Type, string? Subject)? GetSelection(RuleProperties rule)
    {
        if (rule.Action is not null || rule.Filter is not CorrelationRuleFilter filter ||
            !filter.ApplicationProperties.TryGetValue(MessageTypeProperty, out var value) || value is not string type)
            return null;
        var subject = filter.ApplicationProperties.TryGetValue(SubjectProperty, out var text) ? text as string : null;
        var selection = (type, subject);
        if (subject is not null && rule.Name != RuleName(selection)) return null;
        return filter.Equals(CreateFilter(selection)) ? selection : null;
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
