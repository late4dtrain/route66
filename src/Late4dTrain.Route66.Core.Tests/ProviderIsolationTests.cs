using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class ProviderIsolationTests
{
    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void ProvidersKeepTheirOwnConfiguration(bool resolveEarly, Guid id)
    {
        using var fixture = new Scenario();
        this.Given(_ => fixture.GivenAnExistingProvider(resolveEarly, id))
            .When(_ => fixture.WhenAnotherRegistrationChangesSettings())
            .Then(_ => fixture.ThenTheOriginalSettingsRemain(id))
            .And(_ => fixture.ThenOnlyTheSecondProviderCanPublishAsync())
            .BDDfy();
    }

    private sealed record Notice : IEvent;

    private sealed class Scenario : IDisposable
    {
        private readonly ServiceCollection _services = new();
        private ServiceProvider _first = null!;
        private ServiceProvider _second = null!;

        public void GivenAnExistingProvider(bool resolveEarly, Guid id)
        {
            _services.AddRoute66(routes =>
            {
                routes.Source = new Uri($"urn:{id}");
                routes.MessageTypePrefix = "first";
            });
            _first = _services.BuildServiceProvider();
            if (resolveEarly)
            {
                _first.GetRequiredService<MessageEnvelopeFactory>();
                _first.GetRequiredService<IEventRouter>();
            }
        }

        public void WhenAnotherRegistrationChangesSettings()
        {
            _services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:second");
                routes.MessageTypePrefix = "second";
                routes.UseDirect(d => d.Publish<Notice>());
            });
            _second = _services.BuildServiceProvider();
            _services.Clear();
        }

        public void ThenTheOriginalSettingsRemain(Guid id)
        {
            var original = _first.GetRequiredService<MessageEnvelopeFactory>();
            original.Source.ShouldBe($"urn:{id}");
            original.TypeNames.Get(typeof(Notice)).ShouldBe("first.notice");
            _second.GetRequiredService<MessageEnvelopeFactory>().Source.ShouldBe("urn:second");
        }

        public async Task ThenOnlyTheSecondProviderCanPublishAsync()
        {
            var error = await Record.ExceptionAsync(() => _first.GetRequiredService<IEventRouter>().PublishAsync(new Notice()));
            error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("No route found");
            await _second.GetRequiredService<IEventRouter>().PublishAsync(new Notice());
        }

        public void Dispose()
        {
            _second?.Dispose();
            _first?.Dispose();
        }
    }
}
