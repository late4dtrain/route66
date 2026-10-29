using System.Reflection;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class Route66EnvelopeSettingsFixture
{
    private IServiceCollection _services = new ServiceCollection();
    private MessageEnvelopeFactory? _envelopeFactory;

    public void GivenRoute66IsConfiguredWithASource()
    {
        _services = new ServiceCollection();
        _services.AddRoute66(route66Options =>
        {
            route66Options.Source = new Uri("https://late4dtrain.com/dinners");
        });
    }

    public void GivenRoute66IsConfiguredWithoutASource()
    {
        _services = new ServiceCollection();
        _services.AddRoute66(_ => { });
    }

    public void GivenRoute66IsConfiguredWithAMessageTypePrefix()
    {
        _services = new ServiceCollection();
        _services.AddRoute66(route66Options =>
        {
            route66Options.MessageTypePrefix = "com.late4dtrain";
        });
    }

    public void GivenTheSourceIsSetInTheFirstOfTwoAddRoute66Calls()
    {
        _services = new ServiceCollection();
        _services.AddRoute66(route66Options =>
        {
            route66Options.Source = new Uri("https://late4dtrain.com/dinners");
        });
        _services.AddRoute66(_ => { });
    }

    public void WhenResolvingTheEnvelopeFactory()
    {
        _envelopeFactory = _services.BuildServiceProvider().GetRequiredService<MessageEnvelopeFactory>();
    }

    public void ThenTheSourceShouldBe(string expectedSource)
    {
        _envelopeFactory.Should().NotBeNull();

        _envelopeFactory!.Source.Should().Be(expectedSource);
    }

    public void ThenTheSourceShouldBeTheEntryAssemblyName()
    {
        _envelopeFactory.Should().NotBeNull();
        var entryAssemblyName = Assembly.GetEntryAssembly()?.GetName().Name;

        entryAssemblyName.Should().NotBeNullOrEmpty();
        _envelopeFactory!.Source.Should().Be(entryAssemblyName);
    }

    public void ThenAnUnnamedMessageShouldBeNamed(string expectedName)
    {
        _envelopeFactory.Should().NotBeNull();

        _envelopeFactory!.TypeNames.Get(typeof(DinnerIsReady)).Should().Be(expectedName);
    }

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }
}
