using System.Security.Cryptography;
using System.Text;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Inbox.Tests.Fixtures;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Sagas;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Inbox.Tests;

[Trait("Category", "Integration")]
public class PostgreSqlSerializerTests
{
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MixedDeliverySharesOneConnectionWithTheSerializerAndSkipsReadingCommittedDuplicates(bool useOutbox)
    {
        const string variable = RelationalInboxFixture.PostgreSql;
        var value = Environment.GetEnvironmentVariable(variable);
        Skip.If(string.IsNullOrWhiteSpace(value), $"Set {variable} to run this PostgreSQL integration test.");
        var settings = new NpgsqlConnectionStringBuilder(value!)
        {
            Pooling = true,
            Multiplexing = false,
            MinPoolSize = 0,
            MaxPoolSize = 1,
            Timeout = 2
        };
        await using var pool = NpgsqlDataSource.Create(settings);
        var scenario = new Scenario(pool);
        await using var provider = scenario.BuildProvider(useOutbox);
        try
        {
            this.Given(_ => scenario.GivenAMixedEventReceiver(provider))
                .When(_ => scenario.WhenTheBrokerDeliversTheEventTwice())
                .Then(_ => scenario.ThenBothDeliveriesShouldSucceed())
                .And(_ => scenario.ThenOnlyTheFirstDeliveryShouldReadTheBodyAndRunSubscribers())
                .BDDfy();
        }
        finally
        {
            await scenario.PurgeReceiptAsync(provider);
        }
    }

    public sealed record Submitted : IEvent;
    public sealed class State { }

    private sealed class Scenario(NpgsqlDataSource pool) : IMessageSerializer, IEventHandler<Submitted>, IStartSagaHandler<State, Submitted>
    {
        private readonly Uri _source = new($"urn:orders:{Guid.NewGuid():N}");
        private readonly SystemTextJsonMessageSerializer _json = new();
        private ReceivedMessageProcessor _receiver = null!;
        private bool _firstHandled;
        private bool _secondHandled;
        private int _reads;
        private int _ordinaryCalls;
        private int _sagaCalls;

        public ServiceProvider BuildProvider(bool useOutbox)
        {
            var services = new ServiceCollection();
            services.AddSingleton(this);
            services.AddSingleton<IEventHandler<Submitted>>(this);
            services.AddRoute66(routes =>
            {
                routes.Source = _source;
                routes.UseSagas(sagas =>
                {
                    sagas.UseInMemoryStore();
                    sagas.Add<Scenario, State>().Named("orders").StartsWith<Submitted>(_ => "one");
                });
                if (useOutbox)
                {
                    routes.UseOutbox(options => options.UsePostgreSqlStore(pool.CreateConnection));
                }
                else
                {
                    routes.UseInbox(options => options.UsePostgreSqlStore(pool.CreateConnection));
                }
            });
            return services.BuildServiceProvider(validateScopes: true);
        }

        public async Task GivenAMixedEventReceiver(IServiceProvider provider)
        {
            if (provider.GetService<IOutboxStore>() is { } outbox)
            {
                await outbox.InitializeAsync(default);
            }
            else
            {
                await provider.GetRequiredService<IInboxStore>().InitializeAsync(default);
            }

            _receiver = new ReceivedMessageProcessor(new Dictionary<string, Type> { ["submitted"] = typeof(Submitted) },
                this, provider.GetRequiredService<HandlerRunner>());
        }

        public async Task WhenTheBrokerDeliversTheEventTwice()
        {
            var delivery = new MessageEnvelope("input", "urn:sender", "submitted", DateTimeOffset.UtcNow,
                ContentType, "conversation", null, "{}"u8.ToArray());
            _firstHandled = (await _receiver.ProcessAsync(delivery)).IsHandled;
            _secondHandled = (await _receiver.ProcessAsync(delivery)).IsHandled;
        }

        public void ThenBothDeliveriesShouldSucceed()
        {
            _firstHandled.ShouldBeTrue();
            _secondHandled.ShouldBeTrue();
        }

        public void ThenOnlyTheFirstDeliveryShouldReadTheBodyAndRunSubscribers()
        {
            _reads.ShouldBe(1);
            _ordinaryCalls.ShouldBe(1);
            _sagaCalls.ShouldBe(1);
        }

        public Task<int> PurgeReceiptAsync(IServiceProvider provider)
        {
            var owner = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_source.OriginalString)));
            return provider.GetService<IOutboxStore>() is { } outbox
                ? outbox.PurgeAsync(owner, TimeSpan.Zero, 1, default)
                : RelationalInboxFixture.PurgeReceiptsAsync(provider);
        }

        public string ContentType => _json.ContentType;
        public Task<string> SerializeAsync<T>(T message, CancellationToken token) => _json.SerializeAsync(message, token);

        public async Task<object> DeserializeAsync(ReadOnlyMemory<byte> data, Type messageType, CancellationToken token)
        {
            _reads++;
            // Simulate a schema lookup that needs the same pool as the receipt transaction.
            await using var lookup = pool.CreateCommand("SELECT 1");
            await lookup.ExecuteScalarAsync(token);
            return await _json.DeserializeAsync(data, messageType, token);
        }

        public Task HandleAsync(IMessageContext<Submitted> context, CancellationToken token)
        {
            _ordinaryCalls++;
            return Task.CompletedTask;
        }

        public Task HandleAsync(ISagaContext<State, Submitted> context, CancellationToken token)
        {
            _sagaCalls++;
            return Task.CompletedTask;
        }
    }
}
