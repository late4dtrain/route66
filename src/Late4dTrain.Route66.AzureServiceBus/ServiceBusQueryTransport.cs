using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.AzureServiceBus;

// Sends a query to the queue of the application that answers it, and waits for the answer on this application's own
// session of its answer queue; see ServiceBusAnswerReceiver. The query's time to live is the timeout, so it isn't
// answered after nobody is waiting, and the answer gets the same.
public class ServiceBusQueryTransport : IQueryTransport
{
    private readonly ServiceBusSender _sender;
    private readonly ServiceBusAnswerReceiver _answers;
    private readonly MessageEnvelopeFactory _envelopeFactory;
    private readonly IMessageSerializer _serializer;
    private readonly TimeSpan _timeout;
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;

    public ServiceBusQueryTransport(
        ServiceBusSender sender,
        ServiceBusAnswerReceiver answers,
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

        _sender = sender;
        _answers = answers;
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
        await _answers.EnsureStartedAsync(cancellationToken);

        using var expectedAnswer = await MessageSendTelemetry.RecordAsync(_metrics, ServiceBusTelemetry.MessagingSystem, "send", _sender.EntityPath, async telemetry =>
        {
            var envelope = await _envelopeFactory.CreateAsync(message, _serializer, cancellationToken);
            telemetry.SetMessage(envelope);

            var query = ServiceBusMessageFactory.Create(envelope);
            query.ReplyTo = _answers.QueueName;
            query.ReplyToSessionId = _answers.SessionId;
            query.TimeToLive = _timeout;

            var expected = _answers.Pending.Expect(envelope, typeof(TQuery), ServiceBusTelemetry.MessagingSystem, _sender.EntityPath);
            try
            {
                await _sender.SendMessageAsync(query, cancellationToken);
            }
            catch
            {
                expected.Dispose();
                throw;
            }

            ServiceBusLog.QuerySent(_logger, typeof(TQuery).FullName, envelope.Id, _sender.EntityPath, _answers.QueueName, _answers.SessionId);
            return expected;
        });

        return await expectedAnswer.ReadAsync<TResult>(_timeout, _serializer, cancellationToken);
    }
}
