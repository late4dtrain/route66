using AutoFixture.Xunit2;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqTelemetryTests
{
    [Theory]
    [AutoData]
    public void PublishDestination_ForACommandThroughTheDefaultExchange_IsTheQueue(RabbitMqTelemetryFixture fixture)
    {
        this.When(_ => fixture.WhenNamingThePublishDestination("", "make-dinner"))
            .Then(_ => fixture.ThenTheDestinationShouldBe("make-dinner"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishDestination_ForAnEvent_IsTheExchangeAndRoutingKey(RabbitMqTelemetryFixture fixture)
    {
        this.When(_ => fixture.WhenNamingThePublishDestination("dinner-events", "dinner.ready"))
            .Then(_ => fixture.ThenTheDestinationShouldBe("dinner-events:dinner.ready"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishDestination_ForAFanoutWithoutRoutingKey_IsTheExchange(RabbitMqTelemetryFixture fixture)
    {
        this.When(_ => fixture.WhenNamingThePublishDestination("dinner-events", ""))
            .Then(_ => fixture.ThenTheDestinationShouldBe("dinner-events"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ProcessDestination_ForACommand_IsTheQueueOnce(RabbitMqTelemetryFixture fixture)
    {
        this.When(_ => fixture.WhenNamingTheProcessDestination("", "make-dinner", "make-dinner"))
            .Then(_ => fixture.ThenTheDestinationShouldBe("make-dinner"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ProcessDestination_ForAnEvent_IsTheExchangeRoutingKeyAndQueue(RabbitMqTelemetryFixture fixture)
    {
        this.When(_ => fixture.WhenNamingTheProcessDestination("dinner-events", "dinner.ready", "kitchen-dinner-events"))
            .Then(_ => fixture.ThenTheDestinationShouldBe("dinner-events:dinner.ready:kitchen-dinner-events"))
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [Trait("Category", "Integration")]
    [AutoData]
    public void SendingAndReceiving_ThroughTheBroker_IsOneTrace(RabbitMqTelemetryFixture fixture)
    {
        this.Given(_ => fixture.GivenAStartedApplicationThatSendsAndPublishesWhatItReceives())
            .When(_ => fixture.WhenMakeDinnerIsSentAndDinnerIsReadyPublishedWithinATrace())
            .Then(_ => fixture.ThenTheCommandsProcessSpanShouldBeTheChildOfItsPublishSpan())
            .And(_ => fixture.ThenTheEventsSpansShouldBeNamedByExchangeRoutingKeyAndQueue())
            .BDDfy();
    }
}
