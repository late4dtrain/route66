using AutoFixture.Xunit2;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class CloudEventTracingTests
{
    [Theory]
    [AutoData]
    public void CreateAsync_InsideASpan_CarriesItsTraceContext(CloudEventTracingFixture fixture)
    {
        this.When(_ => fixture.WhenAnEnvelopeIsCreatedInsideASpanWithTraceState())
            .Then(_ => fixture.ThenTheEnvelopeShouldCarryTheSpansTraceContext())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CreateAsync_OutsideAnySpan_CarriesNoTraceContext(CloudEventTracingFixture fixture)
    {
        this.When(_ => fixture.WhenAnEnvelopeIsCreatedOutsideAnySpan())
            .Then(_ => fixture.ThenTheEnvelopeShouldCarryNoTraceContext())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void TryRead_ReadsTheDistributedTracingExtension(CloudEventTracingFixture fixture)
    {
        this.When(_ => fixture.WhenACloudEventWithTraceContextUnderEitherPrefixIsRead())
            .Then(_ => fixture.ThenTheTraceContextShouldBeRead())
            .BDDfy();
    }
}
