using AutoFixture.Xunit2;
using Late4dTrain.Route66.Messaging;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

// Fixed vectors from the persisted keys used by the pre-refactoring stores.
public class DeliveryIdentityTests
{
    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void MalformedUnicodeCannotAliasAnotherStoredIdentity(bool consumer, Guid id)
    {
        foreach (var invalid in new[] { id + "\ud800", id + "\ud801" })
        {
            if (consumer)
                Assert.Throws<ArgumentException>(() => DeliveryIdentity.ConsumerKey(invalid));
            else
                Assert.Throws<ArgumentException>(() => new MessageMetadata(invalid, "group", null).Identity.StorageKey);
        }
    }

    [Theory]
    [InlineAutoData(null, "A:9", "3DD3F736BEEFFFB00507AC248935CD0F938E96874FFC2C6E9238D42FC2D90C3F")]
    [InlineAutoData("", "BFD16E4BA835426B6ECFA27CE10EA9690249CD3184F3F86D87493D1290BCD6FE", "A6ECCD3087CB37A5CF29FD2E01F9AF1F76F7F321ACD5E3DE87F1C121D4E14668")]
    [InlineAutoData("urn:shop:🚆", "D40B89D4C47C4B3F7E168FE34C04A8F085261370CF6292BB9862C32B437F908A", "63C50B27DDAC763B8CB6778E586D82BD443C6EDDEA88EFDD8659A055B6FFEBE9")]
    public void StoredIdentitiesRemainStable(string? source, string handled, string receipt, Guid correlationId)
    {
        var scenario = new IdentityScenario();
        this.Given(_ => scenario.GivenADelivery(source, correlationId))
            .When(_ => scenario.WhenReadingItsKeys())
            .Then(_ => scenario.ThenStoredKeysMatch(handled, receipt))
            .BDDfy();
    }

    private sealed class IdentityScenario
    {
        private MessageMetadata _metadata = null!;
        private string _handled = null!;
        private string _receipt = null!;

        public void GivenADelivery(string? source, Guid correlationId)
        {
            _metadata = source is null
                ? new MessageMetadata("A:9", correlationId.ToString(), null)
                : new MessageMetadata(new MessageEnvelope("A:9", source, "order", DateTimeOffset.UnixEpoch,
                    "application/json", correlationId.ToString(), null, ReadOnlyMemory<byte>.Empty));
        }

        public void WhenReadingItsKeys()
        {
            _handled = _metadata.Identity.HandledKey;
            _receipt = _metadata.Identity.StorageKey;
        }

        public void ThenStoredKeysMatch(string handled, string receipt)
        {
            _handled.ShouldBe(handled);
            _receipt.ShouldBe(receipt);
            DeliveryIdentity.ConsumerKey("urn:shop:consumer").ShouldBe("31F03FFF5646E91F845DCF9C2057BC0E6CDD6295F35B5A3DAE4FEC501798ED37");
        }
    }
}
