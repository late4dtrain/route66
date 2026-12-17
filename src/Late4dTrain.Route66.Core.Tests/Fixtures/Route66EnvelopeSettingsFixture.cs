using System.Reflection;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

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
        _envelopeFactory.ShouldNotBeNull();

        _envelopeFactory!.Source.ShouldBe(expectedSource);
    }

    public void ThenTheSourceShouldBeTheEntryAssemblyName()
    {
        _envelopeFactory.ShouldNotBeNull();
        var entryAssemblyName = Assembly.GetEntryAssembly()?.GetName().Name;

        entryAssemblyName.ShouldNotBeNullOrEmpty();
        _envelopeFactory!.Source.ShouldBe(entryAssemblyName);
    }

    public void ThenAnUnnamedMessageShouldBeNamed(string expectedName)
    {
        _envelopeFactory.ShouldNotBeNull();

        _envelopeFactory!.TypeNames.Get(typeof(DinnerIsReady)).ShouldBe(expectedName);
    }

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;
}
