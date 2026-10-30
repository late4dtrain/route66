using System.Text;
using FluentAssertions;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class AmqpCloudEventReaderFixture
{
    private static readonly DateTime SentAt = new(2026, 10, 30, 18, 30, 0, DateTimeKind.Utc);

    private Dictionary<string, object?> _properties = new();
    private MessageEnvelope? _envelope;
    private string? _rejectionReason;

    public void GivenPropertiesWithThePrefix(string prefix)
    {
        _properties = new Dictionary<string, object?>
        {
            [prefix + "specversion"] = "1.0",
            [prefix + "id"] = "message-id",
            [prefix + "source"] = "https://late4dtrain.com/orders",
            [prefix + "type"] = "com.late4dtrain.order.placed.v1",
            [prefix + "time"] = SentAt,
            [prefix + "correlationid"] = "conversation-id",
            [prefix + "causationid"] = "cause-id"
        };
    }

    // As RabbitMQ delivers string headers.
    public void GivenPropertiesAsUtf8Bytes()
    {
        GivenPropertiesWithThePrefix("cloudEvents_");
        _properties = _properties.ToDictionary(
            property => property.Key,
            property => (object?)Encoding.UTF8.GetBytes(property.Value is DateTime time ? time.ToString("O") : (string)property.Value!));
    }

    public void GivenPropertiesWithoutCorrelationOrCausation()
    {
        GivenPropertiesWithThePrefix("cloudEvents_");
        _properties.Remove("cloudEvents_correlationid");
        _properties.Remove("cloudEvents_causationid");
    }

    public void GivenPropertiesWithoutAType()
    {
        GivenPropertiesWithThePrefix("cloudEvents_");
        _properties.Remove("cloudEvents_type");
    }

    public void GivenPropertiesForSpecVersion(string specVersion)
    {
        GivenPropertiesWithThePrefix("cloudEvents_");
        _properties["cloudEvents_specversion"] = specVersion;
    }

    public void WhenReadingThem()
    {
        _envelope = AmqpCloudEventReader.TryRead(
            name => _properties.TryGetValue(name, out var value) ? value : null,
            "application/json",
            "native-message-id",
            Encoding.UTF8.GetBytes("{}"),
            out _rejectionReason);
    }

    public void ThenEveryAttributeShouldBeRead()
    {
        _envelope.Should().NotBeNull();
        var envelope = _envelope!;

        envelope.Id.Should().Be("message-id");
        envelope.Source.Should().Be("https://late4dtrain.com/orders");
        envelope.Type.Should().Be("com.late4dtrain.order.placed.v1");
        envelope.Time.Should().Be(new DateTimeOffset(SentAt));
        envelope.DataContentType.Should().Be("application/json");
        envelope.CorrelationId.Should().Be("conversation-id");
        envelope.CausationId.Should().Be("cause-id");
        Encoding.UTF8.GetString(envelope.Data.Span).Should().Be("{}");
        _rejectionReason.Should().BeNull();
    }

    public void ThenTheCorrelationIdShouldBeTheMessageIdAndThereShouldBeNoCause()
    {
        _envelope.Should().NotBeNull();

        _envelope!.CorrelationId.Should().Be("message-id");
        _envelope.CausationId.Should().BeNull();
    }

    public void ThenItShouldBeRejectedBecause(string reason)
    {
        _envelope.Should().BeNull();
        _rejectionReason.Should().Be(reason);
    }
}
