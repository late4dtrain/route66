using AutoFixture.Xunit2;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Outbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Inbox.Tests;

public class CustomStoreRegistrationTests
{
    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void StoreFactoriesMustProvideASingleton(bool inbox, Guid id)
    {
        var scenario = new Scenario();
        this.Given(_ => scenario.GivenANullFactoryResult(inbox, id))
            .When(_ => scenario.WhenResolvingTheStore(inbox))
            .Then(_ => scenario.ThenTheFactoryFailsOnFirstUse())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void MongoSettingsAreValidatedWithoutContactingAServer(string value)
    {
        var scenario = new Scenario();
        this.Given(_ => scenario.GivenAnUnknownStoreOption(value))
            .When(_ => scenario.WhenSelectingMongo())
            .Then(_ => scenario.ThenOnlyTheSettingPathIsIncluded(value))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void SelectionAndStoreMustRemainUnique(bool secondStore, Guid id)
    {
        var scenario = new Scenario();
        this.Given(_ => scenario.GivenASource(id))
            .When(_ => scenario.WhenRegisteringTwice(secondStore))
            .Then(_ => scenario.ThenRegistrationFailed())
            .BDDfy();
    }

    private sealed record Submit : Late4dTrain.Route66.Abstractions.Messages.ICommand;

    private sealed class Scenario
    {
        private readonly ServiceCollection _services = new();
        private IConfiguration _configuration = null!;
        private Exception? _failure;
        private bool _called;

        private Uri _source = null!;

        public void GivenASource(Guid id) => _source = new Uri($"urn:{id}");

        public void WhenRegisteringTwice(bool secondStore) =>
            _failure = Record.Exception(() => _services.AddRoute66(routes =>
            {
                routes.Source = _source;
                routes.UseInbox(options =>
                {
                    options.UseInMemoryStore();
                    options.For<Submit>();
                    if (!secondStore)
                    {
                        options.For<Submit>();
                    }
                });
                if (secondStore)
                {
                    routes.Services.AddSingleton<IInboxStore>(new InMemoryInboxStore());
                }
            }));

        public void ThenRegistrationFailed() => _failure.ShouldBeOfType<InvalidOperationException>();

        public void GivenANullFactoryResult(bool inbox, Guid id)
        {
            _services.AddRoute66(routes =>
            {
                routes.Source = new Uri($"urn:{id}");
                if (inbox)
                {
                    routes.UseInbox(options => options.UseStore(_ => Missing<IInboxStore>()));
                }
                else
                {
                    routes.UseOutbox(options => options.UseStore(_ => Missing<IOutboxStore>()));
                }
            });
        }

        private T Missing<T>()
        {
            _called = true;
            return default!;
        }

        public void WhenResolvingTheStore(bool inbox)
        {
            using var provider = _services.BuildServiceProvider(true);
            _called.ShouldBeFalse();
            _failure = Record.Exception(() => provider.GetRequiredService(inbox ? typeof(IInboxStore) : typeof(IOutboxStore)));
        }

        public void ThenTheFactoryFailsOnFirstUse()
        {
            _called.ShouldBeTrue();
            _failure.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("factory returned null");
        }

        public void GivenAnUnknownStoreOption(string value) =>
            _configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Inbox:Store:CollectonName"] = value
            }).Build();

        public void WhenSelectingMongo() =>
            _failure = Record.Exception(() => _services.AddRoute66(_configuration, routes =>
                routes.UseInbox(options => options.UseMongoDbStore())));

        public void ThenOnlyTheSettingPathIsIncluded(string value)
        {
            var message = _failure.ShouldBeOfType<InvalidOperationException>().Message;
            message.ShouldContain("Inbox:Store:CollectonName");
            message.ShouldNotContain(value);
        }
    }
}
