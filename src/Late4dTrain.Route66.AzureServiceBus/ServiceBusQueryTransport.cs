using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.AzureServiceBus;

// Sends a query to the queue of the application that answers it, and waits for the answer on this application's own
// session of its answer queue. See ServiceBusAnswerReceiver for shared startup and retirement.
public class ServiceBusQueryTransport : IQueryTransport
{
    private readonly ServiceBusSender _sender;
    private readonly ServiceBusAnswerReceiver _answers;
    private readonly MessageEnvelopeFactory _envelopeFactory;
    private readonly IMessageSerializer _serializer;
    private readonly TimeSpan _timeout;
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;
    private readonly DestinationGate? _capacity;

    public ServiceBusQueryTransport(
        ServiceBusSender sender,
        ServiceBusAnswerReceiver answers,
        MessageEnvelopeFactory envelopeFactory,
        IMessageSerializer serializer,
        TimeSpan timeout,
        ILogger? logger = null,
        Route66Metrics? metrics = null)
        : this(sender, answers, envelopeFactory, serializer, timeout, logger, metrics, null) { }

    /// <summary>Use a caller-owned gate for sending requests. Waiting for a reply holds no sending permit.</summary>
    public ServiceBusQueryTransport(ServiceBusSender sender, ServiceBusAnswerReceiver answers,
        MessageEnvelopeFactory envelopeFactory, IMessageSerializer serializer, TimeSpan timeout,
        ILogger? logger, Route66Metrics? metrics, DestinationGate? capacity)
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
        _capacity = capacity;
    }

    public Task<TResult> QueryAsync<TQuery, TResult>(TQuery message, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResult>
    {
        return _answers.Pending.ExecuteAsync<TResult>(typeof(TQuery), ServiceBusTelemetry.MessagingSystem, _sender.EntityPath,
            _timeout, _serializer, PublishAsync, cancellationToken);

        async Task PublishAsync(PendingQueries.Request request)
        {
            // Admission covers shared startup, serialization and publication, never waiting for the answer.
            using var lease = _capacity is null ? null : await _capacity.EnterAsync(request.Token);
            await _answers.EnsureStartedAsync(request.Token);
            await MessageSendTelemetry.RecordAsync(_metrics, ServiceBusTelemetry.MessagingSystem, "send", _sender.EntityPath,
                async telemetry =>
                {
                    var envelope = await request.PrepareAsync(_envelopeFactory, message);
                    telemetry.SetMessage(envelope);

                    var query = ServiceBusMessageFactory.Create(envelope);
                    query.ReplyTo = _answers.QueueName;
                    query.ReplyToSessionId = _answers.SessionId;
                    query.TimeToLive = request.TimeToLive;
                    await ServiceBusPublishing.SendAsync(_sender, query, lease, request.Token);
                    ServiceBusLog.QuerySent(_logger, typeof(TQuery).FullName, envelope.Id, _sender.EntityPath, _answers.QueueName, _answers.SessionId);
                });
        }
    }
}
