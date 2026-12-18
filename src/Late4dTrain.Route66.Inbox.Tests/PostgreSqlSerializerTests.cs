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
    // Keep pooled socket I/O on the thread pool through BDDfy steps and asynchronous cleanup.
    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task MixedDeliverySharesOneConnectionWithTheSerializerAndSkipsReadingCommittedDuplicates(
        bool useOutbox, bool decoratedCommand) =>
        ExerciseAsync(useOutbox, decoratedCommand, withSaga: true);

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task OrdinaryDeliveryChecksItsReceiptAndReleasesTheConnectionBeforeDecoding(bool useOutbox, bool command) =>
        ExerciseAsync(useOutbox, command, withSaga: false);

    private Task ExerciseAsync(bool useOutbox, bool command, bool withSaga) =>
        Task.Run(async () =>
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
            var scenario = new Scenario(pool, command, withSaga);
            await using var provider = scenario.BuildProvider(useOutbox);
            try
            {
                this.Given(_ => scenario.GivenAReceiptProtectedReceiver(provider))
                    .When(_ => scenario.WhenTheBrokerDeliversTheMessageTwice())
                    .Then(_ => scenario.ThenBothDeliveriesShouldSucceed())
                    .And(_ => scenario.ThenOnlyTheFirstDeliveryShouldReadTheBodyAndRunSubscribers())
                    .BDDfy();
            }
            finally
            {
                await scenario.PurgeReceiptAsync(provider);
            }
        });

    public sealed record Submit : ICommand;
    public sealed record Submitted : IEvent;
    public sealed class State { }

    private sealed class Decorator(Scenario scenario, ICommandHandler<Submit> adapter) : ICommandHandler<Submit>
    {
        public Task HandleAsync(IMessageContext<Submit> context, CancellationToken token)
        {
            scenario.OrdinaryCalls++;
            return adapter.HandleAsync(context, token);
        }
    }

    private sealed class Scenario(NpgsqlDataSource pool, bool command, bool withSaga) : IMessageSerializer,
        IEventHandler<Submitted>, ICommandHandler<Submit>, IStartSagaHandler<State, Submitted>, IStartSagaHandler<State, Submit>
    {
        private readonly Uri _source = new($"urn:orders:{Guid.NewGuid():N}");
        private readonly SystemTextJsonMessageSerializer _json = new();
        private ReceivedMessageProcessor _receiver = null!;
        private bool _firstHandled;
        private bool _secondHandled;
        private int _reads;
        public int OrdinaryCalls { get; set; }
        private int _sagaCalls;

        public ServiceProvider BuildProvider(bool useOutbox)
        {
            var services = new ServiceCollection();
            services.AddSingleton(this);
            services.AddSingleton<IEventHandler<Submitted>>(this);
            if (!withSaga && command) services.AddSingleton<ICommandHandler<Submit>>(this);
            services.AddRoute66(routes =>
            {
                routes.Source = _source;
                if (withSaga)
                {
                    routes.UseSagas(sagas =>
                    {
                        sagas.UseInMemoryStore();
                        sagas.Add<Scenario, State>().Named("orders")
                            .StartsWith<Submitted>(_ => "one")
                            .StartsWith<Submit>(_ => "one");
                    });
                }
                if (useOutbox)
                {
                    routes.UseOutbox(options => options.UsePostgreSqlStore(pool.CreateConnection));
                }
                else
                {
                    routes.UseInbox(options => options.UsePostgreSqlStore(pool.CreateConnection));
                }
            });
            if (withSaga && command)
            {
                var adapter = services.Single(d => d.ServiceType == typeof(ICommandHandler<Submit>));
                services.Remove(adapter);
                services.AddTransient<ICommandHandler<Submit>>(provider => new Decorator(this,
                    (ICommandHandler<Submit>)ActivatorUtilities.CreateInstance(provider, adapter.ImplementationType!)));
            }

            return services.BuildServiceProvider(validateScopes: true);
        }

        public async Task GivenAReceiptProtectedReceiver(IServiceProvider provider)
        {
            if (provider.GetService<IOutboxStore>() is { } outbox)
            {
                await outbox.InitializeAsync(default);
            }
            else
            {
                await provider.GetRequiredService<IInboxStore>().InitializeAsync(default);
            }

            _receiver = new ReceivedMessageProcessor(new Dictionary<string, Type>
            {
                ["submitted"] = command ? typeof(Submit) : typeof(Submitted)
            },
                this, provider.GetRequiredService<HandlerRunner>());
        }

        public async Task WhenTheBrokerDeliversTheMessageTwice()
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
            OrdinaryCalls.ShouldBe(1);
            _sagaCalls.ShouldBe(withSaga ? 1 : 0);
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
            OrdinaryCalls++;
            return Task.CompletedTask;
        }

        public Task HandleAsync(IMessageContext<Submit> context, CancellationToken token)
        {
            OrdinaryCalls++;
            return Task.CompletedTask;
        }

        public Task HandleAsync(ISagaContext<State, Submit> context, CancellationToken token)
        {
            _sagaCalls++;
            return Task.CompletedTask;
        }

        public Task HandleAsync(ISagaContext<State, Submitted> context, CancellationToken token)
        {
            _sagaCalls++;
            return Task.CompletedTask;
        }
    }
}
