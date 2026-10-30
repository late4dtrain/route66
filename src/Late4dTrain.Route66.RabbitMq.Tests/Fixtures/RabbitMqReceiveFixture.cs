using System.Text;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;

namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

public class RabbitMqReceiveFixture
{
    // Well-formed but unreachable. Receive loops only connect when started, which these tests don't do.
    private const string ConnectionString = "amqp://route66:route66@route66-tests.invalid:5672/";

    private IServiceCollection _services = new ServiceCollection();
    private ServiceProvider? _serviceProvider;
    private MessageEnvelope? _sent;
    private BasicProperties? _sentProperties;
    private MessageEnvelope? _read;
    private Action? _registerAction;

    public void GivenAMessageSentFromInsideAnotherHandler()
    {
        using (MessageScope.BeginHandling(new MessageMetadata("senders-message-id", "senders-conversation", null)))
        {
            _sent = new MessageEnvelopeFactory(new Uri("https://late4dtrain.com/route66-tests"))
                .CreateAsync(new MakeDinner(Guid.NewGuid()), new SystemTextJsonMessageSerializer())
                .GetAwaiter()
                .GetResult();
        }

        _sentProperties = RabbitMqMessageFactory.CreateProperties(_sent);
    }

    public void GivenReceiveRoutesForTwoQueues()
    {
        _services = new ServiceCollection();
        _services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        _services.AddRoute66(route66Options =>
        {
            route66Options.UseRabbitMq(ConnectionString, rabbitMq =>
            {
                rabbitMq.Receive<MakeDinner>().From("make-dinner");
                rabbitMq.Receive<DinnerIsReady>().From("kitchen-dinner-events");
            });
        });
    }

    public void WhenBuildingTheServiceProvider()
    {
        _serviceProvider = _services.BuildServiceProvider();
    }

    // RabbitMQ hands string headers back as UTF-8 bytes.
    public void WhenReadingItAsTheBrokerDeliversIt()
    {
        var delivered = new BasicProperties
        {
            MessageId = _sentProperties!.MessageId,
            ContentType = _sentProperties.ContentType,
            Headers = _sentProperties.Headers!.ToDictionary(
                header => header.Key,
                header => header.Value is string text ? (object?)Encoding.UTF8.GetBytes(text) : header.Value)
        };

        _read = RabbitMqMessageReader.TryRead(delivered, _sent!.Data, out _);
    }

    public void WhenReceivingACommandThatHasNoHandler()
    {
        _registerAction = () => new ServiceCollection().AddRoute66(route66Options =>
        {
            route66Options.UseRabbitMq(ConnectionString, rabbitMq => rabbitMq.Receive<MakeDinner>().From("make-dinner"));
        });
    }

    public void ThenTheEnvelopeShouldMatchTheOneThatWasSent()
    {
        _read.Should().NotBeNull();
        var read = _read!;
        var sent = _sent!;

        read.Id.Should().Be(sent.Id);
        read.Source.Should().Be(sent.Source);
        read.Type.Should().Be("com.late4dtrain.dinner.make.v1");
        read.Time.Should().Be(sent.Time);
        read.DataContentType.Should().Be(sent.DataContentType);
        read.CorrelationId.Should().Be("senders-conversation");
        read.CausationId.Should().Be("senders-message-id");
        read.Data.ToArray().Should().Equal(sent.Data.ToArray());
    }

    public void ThenThereShouldBeTwoReceiveLoopsAndOneHostedService()
    {
        var serviceProvider = _serviceProvider!;

        serviceProvider.GetServices<RabbitMqReceiveLoop>().Should().HaveCount(2);
        serviceProvider.GetServices<IHostedService>().Should().ContainSingle();
    }

    public void ThenRegistrationShouldFailBecauseTheCommandHasNoHandler()
    {
        _registerAction.Should().NotBeNull();

        _registerAction!.Should().Throw<InvalidOperationException>().WithMessage($"No command handler registered for command type {typeof(MakeDinner).FullName}");
    }

    [MessageType("com.late4dtrain.dinner.make.v1")]
    public sealed record MakeDinner(Guid DinnerId) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        public Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}
