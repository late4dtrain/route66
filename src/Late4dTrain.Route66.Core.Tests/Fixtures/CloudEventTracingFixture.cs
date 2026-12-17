using System.Diagnostics;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Shouldly;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class CloudEventTracingFixture
{
    private readonly MessageEnvelopeFactory _envelopeFactory = new(new Uri("https://late4dtrain.com/route66-tests"));
    private MessageEnvelope? _envelope;
    private Activity? _span;

    public void WhenAnEnvelopeIsCreatedInsideASpanWithTraceState()
    {
        _span = new Activity("send make-dinner").SetIdFormat(ActivityIdFormat.W3C).Start();
        _span.TraceStateString = "route66=test";
        try
        {
            _envelope = _envelopeFactory.CreateAsync(new MakeDinner(Guid.NewGuid()), new SystemTextJsonMessageSerializer()).GetAwaiter().GetResult();
        }
        finally
        {
            _span.Stop();
        }
    }

    public void WhenAnEnvelopeIsCreatedOutsideAnySpan()
    {
        Activity.Current = null;
        _envelope = _envelopeFactory.CreateAsync(new MakeDinner(Guid.NewGuid()), new SystemTextJsonMessageSerializer()).GetAwaiter().GetResult();
    }

    public void WhenACloudEventWithTraceContextUnderEitherPrefixIsRead()
    {
        var properties = new Dictionary<string, object?>
        {
            ["cloudEvents_specversion"] = "1.0",
            ["cloudEvents_id"] = "message-1",
            ["cloudEvents_type"] = "com.late4dtrain.make_dinner",
            ["cloudEvents_traceparent"] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
            ["cloudEvents:tracestate"] = "route66=test"
        };

        _envelope = AmqpCloudEventReader.TryRead(name => properties.GetValueOrDefault(name), "application/json", null, "{}"u8.ToArray(), out _);
    }

    public void ThenTheEnvelopeShouldCarryTheSpansTraceContext()
    {
        _envelope!.TraceParent.ShouldBe(_span!.Id);
        _envelope!.TraceParent.ShouldStartWith("00-", Case.Sensitive);
        _envelope.TraceState.ShouldBe("route66=test");
    }

    public void ThenTheEnvelopeShouldCarryNoTraceContext()
    {
        _envelope!.TraceParent.ShouldBeNull();
        _envelope.TraceState.ShouldBeNull();
    }

    public void ThenTheTraceContextShouldBeRead()
    {
        _envelope!.TraceParent.ShouldBe("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01");
        _envelope.TraceState.ShouldBe("route66=test");
    }

    public sealed record MakeDinner(Guid DinnerId) : ICommand;
}
