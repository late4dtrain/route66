using AutoFixture.Xunit2;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqConfigurationTests
{
    [Theory]
    [AutoData]
    public void UseRabbitMq_FromAppSettings_TakesTheRoutesBindingsAndEnsureCreated(RabbitMqConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenAppSettings("""
                {
                  "Route66": {
                    "MessageTypeAssemblies": [ "Late4dTrain.Route66.RabbitMq.Tests" ],
                    "RabbitMq": {
                      "ConnectionString": "amqp://guest:guest@localhost:5672/",
                      "MaxConcurrentMessages": 4,
                      "EnsureCreated": true,
                      "Send": [ { "MessageType": "com.late4dtrain.configured.dinner.make.v1", "Queue": "make-dinner" } ],
                      "Publish": [ { "MessageType": "com.late4dtrain.configured.dinner.ready.v1", "Exchange": "dinner-events", "RoutingKey": "dinner.ready" } ],
                      "Receive": [
                        { "MessageType": "com.late4dtrain.configured.dinner.make.v1", "Queue": "make-dinner" },
                        { "MessageType": "com.late4dtrain.configured.dinner.ready.v1", "Queue": "kitchen-dinner-events" },
                        { "MessageType": "com.late4dtrain.configured.table.booked.v1", "Queue": "kitchen-table-events", "BoundTo": [ { "Exchange": "table-events" } ] }
                      ]
                    }
                  }
                }
                """))
            .When(_ => fixture.WhenRoute66IsAddedFromConfiguration())
            .Then(_ => fixture.ThenEnsureCreatedShouldDeclareTheConfiguredQueuesExchangesAndBindings())
            .And(_ => fixture.ThenThereShouldBeAReceiveLoopPerQueue())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseRabbitMq_WithAMisspeltBindingSetting_FailsNamingIt(RabbitMqConfigurationFixture fixture)
    {
        this.Given(_ => fixture.GivenAppSettings("""
                { "Route66": { "RabbitMq": {
                  "ConnectionString": "amqp://guest:guest@localhost:5672/",
                  "Receive": [ { "MessageType": "com.late4dtrain.configured.dinner.make.v1", "Queue": "make-dinner", "BoundTo": [ { "Exchange": "x", "BindingKy": "#" } ] } ] } } }
                """))
            .When(_ => fixture.WhenAddingRoute66FromConfiguration())
            .Then(_ => fixture.ThenItShouldFailWith("Route66:RabbitMq:Receive:0:BoundTo:0:BindingKy isn't a setting Route66 knows.*"))
            .BDDfy();
    }
}
