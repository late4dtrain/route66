using System.Security.Claims;
using AutoFixture.Xunit2;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Operations;
using Late4dTrain.Route66.Operations.Recovery;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recovery;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

[Trait("Category", "Integration")]
public class ServiceBusRecoveryNamespaceTests
{
    [ServiceBusNamespaceTheory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task DeadLettersAreImportedOnlyAfterDurableHandoff(bool subscription, Guid id)
    {
        await using var fixture = new Scenario(id, subscription);
        this.Given(_ => fixture.GivenAnEventInTheDeadLetterQueue())
            .When(_ => fixture.WhenTheStoreReplyIsLostBeforeAcknowledgement())
            .Then(_ => fixture.ThenReimportingTheSameDeliveryKeepsOneQuarantine())
            .And(_ => fixture.AndOnlyAnExplicitResumeRunsTheOriginalConsumer())
            .BDDfy();
    }

    private sealed record Placed(Guid OrderId) : IEvent;

    private sealed class Scenario(Guid id, bool subscription) : IAsyncDisposable, IEventHandler<Placed>
    {
        private const string Endpoint = "orders.projection";
        private readonly ServiceBusTestSettings _settings = new();
        private string _source = null!;
        private readonly List<string> _delivered = new();
        private ServiceProvider _services = null!;
        private string _messageId = null!;
        private RecoverySummary _record = null!;
        private RecoveryDispatcher Dispatcher => _services.GetRequiredService<RecoveryDispatcher>();
        private readonly ClaimsPrincipal _operator = new(new ClaimsIdentity("incident"));
        private Route66Management _management = null!;
        private const string Subscriber = "projection";
        private ServiceBusAdministrationClient? _admin;
        private ServiceBusClient? _client;
        private bool _created;

        public async Task GivenAnEventInTheDeadLetterQueue()
        {
            _source = _settings.Entity(subscription ? "orders-topic" : "orders-queue");
            _admin = _settings.IsLocal ? _settings.Administration() : null;
            if (_admin is not null && subscription)
            {
                await _admin.CreateTopicAsync(_source);
                _created = true;
                await _admin.CreateSubscriptionAsync(_source, Subscriber);
            }
            else if (_admin is not null)
            {
                await _admin.CreateQueueAsync(_source);
                _created = true;
            }

            _services = Build();
            _client = _settings.Client();
            await using var sender = _client.CreateSender(_source);
            await using var receiver = subscription ? _client.CreateReceiver(_source, Subscriber) : _client.CreateReceiver(_source);
            await sender.SendMessageAsync(ServiceBusMessageFactory.Create(await EnvelopeAsync()));
            var message = (await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(30))).ShouldNotBeNull();
            await receiver.DeadLetterMessageAsync(message, "Test");
        }

        public async Task WhenTheStoreReplyIsLostBeforeAcknowledgement()
        {
            var interrupted = new ServiceBusDeadLetterImporter(_client!, _source, subscription ? Subscriber : null,
                _services.GetRequiredService<BrokerEndpoint>(), new LostResponse(Dispatcher));
            await Assert.ThrowsAsync<IOException>(() => interrupted.ImportAsync(1));
        }

        public async ValueTask DisposeAsync()
        {
            await using var provider = _services;
            await using var client = _client;
            if (!_created) return;
            try
            {
                if (subscription)
                    await _admin!.DeleteTopicAsync(_source);
                else
                    await _admin!.DeleteQueueAsync(_source);
            }
            catch (ServiceBusException)
            {
                // A retried delete can observe that the first request already removed the entity.
                // Accept cleanup only after an independent lookup confirms it is gone.
                var exists = subscription
                    ? await _admin!.TopicExistsAsync(_source)
                    : await _admin!.QueueExistsAsync(_source);
                if (exists.Value) throw;
            }
        }

        private ServiceProvider Build()
        {
            var services = new ServiceCollection();
            services.AddSingleton<IEventHandler<Placed>>(this);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:orders:reader");
                routes.UseRecovery(options => options.UseInMemoryStoreForTests());
                _settings.Register(routes, bus =>
                {
                    var receive = bus.Receive<Placed>().DurableRetry(Endpoint, importDeadLetters: true);
                    if (subscription)
                        receive.From(_source, Subscriber);
                    else
                        receive.From(_source);
                });
            });
            return services.BuildServiceProvider(validateScopes: true);
        }

        private async Task<MessageEnvelope> EnvelopeAsync()
        {
            var envelope = await new MessageEnvelopeFactory(new Uri("urn:orders:publisher"))
                .CreateAsync(new Placed(id), new SystemTextJsonMessageSerializer());
            _messageId = envelope.Id;
            return envelope;
        }

        public async Task ThenReimportingTheSameDeliveryKeepsOneQuarantine()
        {
            _record = (await Dispatcher.ListAsync()).ShouldHaveSingleItem();
            _record.EndpointId.ShouldBe(Endpoint);
            _record.Status.ShouldBe(RecoveryStatus.Quarantined);
            _record.CanResume.ShouldBeTrue();
            var importer = _services.GetServices<ServiceBusDeadLetterImporter>().Single(x => x.EndpointId == Endpoint);
            _services.GetServices<IDeadLetterImporter>().Single().ShouldBeSameAs(importer);
            var target = new RecoveryManagementEndpoint("orders", Endpoint, Dispatcher, importSource: "native", importer: importer);
            _management = new Route66Management([target], (_, _, _, _, _) => ValueTask.FromResult<string?>("on-call"),
                allowResume: true, allowImport: true);
            (await _management.ImportAsync(_operator, "orders", Endpoint, "native", 1)).ShouldBe(1);
            (await _management.ImportAsync(_operator, "orders", Endpoint, "native", 1)).ShouldBe(0);
            (await Dispatcher.ListAsync()).ShouldHaveSingleItem().Revision.ShouldBe(_record.Revision);
            (await Dispatcher.DrainAsync()).ShouldBe(0);
            _delivered.ShouldBeEmpty();
        }

        public async Task AndOnlyAnExplicitResumeRunsTheOriginalConsumer()
        {
            var failed = (await _management.ListFailedAsync(_operator, "orders", Endpoint)).Items.ShouldHaveSingleItem();
            var preview = await _management.PreviewAsync(_operator, "orders", Endpoint, failed.RecordId);
            preview.CanResume.ShouldBeTrue();
            Task<AcceptedResume> Resume() => _management.ResumeAsync(_operator, "orders", Endpoint, preview.RecordId,
                preview.Revision, "repair", "Projection restored");
            var accepted = await Resume();
            (await Resume()).Revision.ShouldBe(accepted.Revision);
            _delivered.ShouldBeEmpty();
            (await Dispatcher.DrainAsync()).ShouldBe(1);
            (await Dispatcher.DrainAsync()).ShouldBe(0);
            _delivered.ShouldHaveSingleItem().ShouldBe(_messageId);
            var completed = await _management.PreviewAsync(_operator, "orders", Endpoint, preview.RecordId);
            completed.State.ShouldBe("Completed");
        }

        public Task HandleAsync(IMessageContext<Placed> context, CancellationToken cancellationToken)
        {
            context.Message.OrderId.ShouldBe(id);
            _delivered.Add(context.MessageId);
            return Task.CompletedTask;
        }
    }

    private sealed class LostResponse(IBrokerRecovery storage) : IBrokerRecovery
    {
        public Task<ReceiveResult> ProcessAsync(BrokerEndpoint endpoint, MessageEnvelope envelope, CancellationToken token) =>
            throw new InvalidOperationException("Import cannot invoke the live receiver.");

        public async Task ImportAsync(BrokerEndpoint endpoint, MessageEnvelope? envelope, string reference, ReadOnlyMemory<byte> body,
            CancellationToken token)
        {
            await storage.ImportAsync(endpoint, envelope, reference, body, token);
            throw new IOException("The store response was lost.");
        }
    }
}
