using AutoFixture.Xunit2;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqQueryRegistrationTests
{
    [Theory]
    [AutoData]
    public void Query_OfACommand_FailsSayingItIsntAQuery(RabbitMqQueryRegistrationFixture fixture)
    {
        this.When(_ => fixture.WhenACommandIsRoutedAsAQuery())
            .Then(_ => fixture.ThenItShouldFailWith("Query<MakeDinner>() has to be a query, an IQuery<TResult>; *MakeDinner isn't."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_OfAQueryWithoutAHandler_FailsDuringAddRoute66(RabbitMqQueryRegistrationFixture fixture)
    {
        this.When(_ => fixture.WhenAQueryWithoutAHandlerIsReceived())
            .Then(_ => fixture.ThenItShouldFailWith("No query handler registered for query type *GetDinner"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_OfAMessageThatIsNoneOfTheKinds_FailsSayingWhatCanBeReceived(RabbitMqQueryRegistrationFixture fixture)
    {
        this.When(_ => fixture.WhenAMessageThatIsntACommandEventOrQueryIsReceived())
            .Then(_ => fixture.ThenItShouldFailWith("Only commands, events and queries can be received; *Note is none of them."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Query_WithATimeoutThatIsntPositive_FailsDuringAddRoute66(RabbitMqQueryRegistrationFixture fixture)
    {
        this.When(_ => fixture.WhenAQueryIsRoutedWithAZeroTimeout())
            .Then(_ => fixture.ThenItShouldFailWith("QueryTimeout is 00:00:00; it must be positive."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void EnsureCreated_DeclaresTheQueuesQueriesAreSentToAndReceivedFrom(RabbitMqQueryRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatQueriesOneQueueAndAnswersFromAnother())
            .When(_ => fixture.WhenBuildingTheServiceProvider())
            .Then(_ => fixture.ThenEnsureCreatedShouldDeclareBothQueues())
            .And(_ => fixture.ThenTheAnsweringQueueShouldHaveAReceiveLoop())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseRabbitMq_FromAppSettings_TakesQueryRoutesAndReceivedQueries(RabbitMqQueryRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenAppSettings("""
                {
                  "Route66": {
                    "MessageTypeAssemblies": [ "Late4dTrain.Route66.RabbitMq.Tests" ],
                    "RabbitMq": {
                      "ConnectionString": "amqp://guest:guest@localhost:5672/",
                      "QueryTimeout": "00:00:05",
                      "EnsureCreated": true,
                      "Query": [ { "MessageType": "com.late4dtrain.queries.dinner.get.v1", "Queue": "kitchen-queries" } ],
                      "Receive": [ { "MessageType": "com.late4dtrain.queries.menu.get.v1", "Queue": "bar-queries" } ]
                    }
                  }
                }
                """))
            .When(_ => fixture.WhenRoute66IsAddedFromConfiguration())
            .Then(_ => fixture.ThenEnsureCreatedShouldDeclareBothQueues())
            .And(_ => fixture.ThenTheAnsweringQueueShouldHaveAReceiveLoop())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseRabbitMq_FromAppSettings_WithAQueryRouteNamingACommand_FailsNamingTheSetting(RabbitMqQueryRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenAppSettings("""
                { "Route66": { "MessageTypeAssemblies": [ "Late4dTrain.Route66.RabbitMq.Tests" ], "RabbitMq": {
                  "ConnectionString": "amqp://guest:guest@localhost:5672/",
                  "Query": [ { "MessageType": "com.late4dtrain.queries.dinner.make.v1", "Queue": "kitchen-queries" } ] } } }
                """))
            .When(_ => fixture.WhenAddingRoute66FromConfiguration())
            .Then(_ => fixture.ThenItShouldFailWith("Route66:RabbitMq:Query:0:MessageType names *MakeDinner, which isn't a query."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseRabbitMq_FromAppSettings_WithAQueryTimeoutThatIsntPositive_Fails(RabbitMqQueryRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenAppSettings("""
                { "Route66": { "MessageTypeAssemblies": [ "Late4dTrain.Route66.RabbitMq.Tests" ], "RabbitMq": {
                  "ConnectionString": "amqp://guest:guest@localhost:5672/",
                  "QueryTimeout": "00:00:00",
                  "Query": [ { "MessageType": "com.late4dtrain.queries.dinner.get.v1", "Queue": "kitchen-queries" } ] } } }
                """))
            .When(_ => fixture.WhenAddingRoute66FromConfiguration())
            .Then(_ => fixture.ThenItShouldFailWith("QueryTimeout is 00:00:00; it must be positive."))
            .BDDfy();
    }
}
