using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

public sealed class ServiceBusEntityRaceFixture
{
    private readonly InMemoryServiceBusAdministrationClient _client = new();
    private readonly ServiceBusEntityCreator _creator;
    private readonly string _subscription;
    private readonly string _answerQueue;
    private Exception? _failure;

    public ServiceBusEntityRaceFixture(Guid id)
    {
        _creator = new ServiceBusEntityCreator(_client, NullLogger.Instance);
        _subscription = $"board-{id:N}";
        _answerQueue = $"answers-{id:N}";
    }

    public async Task GivenAnExistingRuleFor(string type)
    {
        await _creator.EnsureSubscriptionCreatedAsync("orders", _subscription, new[] { type });
        _client.Created.Clear();
    }

    public void GivenAnotherInstanceAddsAnEquivalentRule()
    {
        _client.RuleCreatedMeanwhile = ServiceBusModelFactory.RuleProperties("ready",
            new CorrelationRuleFilter { ApplicationProperties = { ["cloudEvents_type"] = "ready" } }, null);
    }

    public void GivenAnotherInstanceAddsACatchAllRuleWithTheSameName()
    {
        _client.RuleCreatedMeanwhile = ServiceBusModelFactory.RuleProperties("ready", new TrueRuleFilter(), null);
    }

    public void GivenAnotherInstanceCreatesTheAnswerQueue(bool withSessions)
    {
        _client.EverythingIsCreatedMeanwhile = true;
        _client.CompetingCreatorEnablesSessions = withSessions;
    }

    public Task WhenAddingTheCollidingType(string type) =>
        _creator.EnsureSubscriptionCreatedAsync("orders", _subscription, new[] { type });

    public async Task WhenEnsuringBothTypesAreReceived()
    {
        _failure = await Record.ExceptionAsync(() =>
            _creator.EnsureSubscriptionCreatedAsync("orders", _subscription, new[] { "accepted", "ready" }));
    }

    public async Task WhenEnsuringTheAnswerQueueExists()
    {
        _failure = await Record.ExceptionAsync(() => _creator.EnsureAnswerQueueCreatedAsync(_answerQueue));
    }

    public void ThenTheSubscriptionShouldSelect(string first, string second)
    {
        _failure.ShouldBeNull();
        var rules = _client.Subscriptions[("orders", _subscription)];
        rules.Select(rule => rule.Filter.ShouldBeOfType<CorrelationRuleFilter>()
            .ApplicationProperties["cloudEvents_type"].ShouldBeOfType<string>()).ToArray().ShouldBe(new[] { first, second });
    }

    public void ThenTheFailureShouldNameTheRuleAndSubscription()
    {
        var error = _failure.ShouldBeOfType<InvalidOperationException>();
        error.Message.ShouldContain("Rule 'ready'", Case.Sensitive);
        error.Message.ShouldContain(_subscription, Case.Sensitive);
    }

    public void ThenTheFailureShouldExplainWhyTheQueueNeedsSessions()
    {
        var error = _failure.ShouldBeOfType<InvalidOperationException>();
        error.Message.ShouldContain($"Queue {_answerQueue}", Case.Sensitive);
        error.Message.ShouldContain("doesn't have sessions", Case.Sensitive);
    }

    public void ThenTheAnswerQueueShouldRequireSessions()
    {
        _failure.ShouldBeNull();
        _client.SessionQueues.ShouldContain(_answerQueue);
    }

    public void ThenThisInstanceShouldHaveCreatedNothing() => _client.Created.ShouldBeEmpty();
}
