using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.RabbitMq;

// Sends a query to the queue of the application that answers it, and waits for the answer, which comes back through
// direct reply-to; see RabbitMqQueryChannel. The query expires from the queue once the timeout has passed, so it isn't
// answered after nobody is waiting.
public class RabbitMqQueryTransport : IQueryTransport
{
    internal DestinationGate? Gate { get; set; }

    private readonly RabbitMqQueryChannel _channel;
    private readonly string _queueName;
    private readonly MessageEnvelopeFactory _envelopeFactory;
    private readonly IMessageSerializer _serializer;
    private readonly TimeSpan _timeout;
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;

    public RabbitMqQueryTransport(
        RabbitMqQueryChannel channel,
        string queueName,
        MessageEnvelopeFactory envelopeFactory,
        IMessageSerializer serializer,
        TimeSpan timeout,
        ILogger? logger = null,
        Route66Metrics? metrics = null)
    {
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "A query timeout must be positive.");
        }

        _channel = channel;
        _queueName = queueName;
        _envelopeFactory = envelopeFactory;
        _serializer = serializer;
        _timeout = timeout;
        _logger = logger ?? NullLogger.Instance;
        _metrics = metrics ?? Route66Metrics.Shared;
    }

    // Throws QueryTimeoutException when no answer comes within the timeout, and QueryFailedException when the answering
    // application sends back a failure.
    public async Task<TResult> QueryAsync<TQuery, TResult>(TQuery message, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResult>
    {
        var destination = RabbitMqTelemetry.PublishDestination(string.Empty, _queueName);

        using var expectedAnswer = Gate is { } gate
            ? await RabbitMqPublisher.SendAdmittedAsync<PendingQueries.ExpectedAnswer>(gate, _metrics, destination, cancellationToken, Publish)
            : await MessageSendTelemetry.RecordAsync(_metrics, RabbitMqTelemetry.MessagingSystem, "publish", destination, telemetry => Publish(telemetry, null));
        return await expectedAnswer.ReadAsync<TResult>(_timeout, _serializer, cancellationToken);

        async Task<PendingQueries.ExpectedAnswer> Publish(MessageSendTelemetry telemetry, AdmissionLease? admission)
        {
            telemetry.SetTag(RabbitMqTelemetry.RoutingKeyTag, _queueName);
            var envelope = await _envelopeFactory.CreateAsync(message, _serializer, cancellationToken);
            telemetry.SetMessage(envelope);

            var expected = _channel.Pending.Expect(envelope, typeof(TQuery), RabbitMqTelemetry.MessagingSystem, destination);
            try
            {
                await RabbitMqPublisher.ConfirmAsync(admission,
                    _channel.PublishAsync(_queueName, RabbitMqMessageFactory.CreateQueryProperties(envelope, _timeout),
                        envelope.Data, cancellationToken), cancellationToken);
            }
            catch
            {
                expected.Dispose();
                throw;
            }

            RabbitMqLog.QuerySent(_logger, typeof(TQuery).FullName, envelope.Id, _queueName);
            return expected;
        }
    }
}
