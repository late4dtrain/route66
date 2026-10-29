using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.InProcess.Tests.Scanning;

// Everything RegisterHandlersFromAssembly finds when it scans this assembly.
public static class ScanTargets
{
    public sealed record LocalCommand(Guid Id) : ICommand
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record LocalQuery(Guid Id) : IQuery<string>
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record LocalEvent(Guid Id) : IEvent
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    // Handled by another service over a broker, so this assembly has no handlers for them.
    public sealed record RemoteCommand(Guid Id) : ICommand
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record RemoteEvent(Guid Id) : IEvent
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed class HandledMessages
    {
        public List<object> Messages { get; } = new();
    }

    public sealed class LocalCommandHandler : ICommandHandler<LocalCommand>
    {
        private readonly HandledMessages _handledMessages;

        public LocalCommandHandler(HandledMessages handledMessages)
        {
            _handledMessages = handledMessages;
        }

        public Task HandleAsync(LocalCommand command, CancellationToken cancellationToken = default)
        {
            _handledMessages.Messages.Add(command);
            return Task.CompletedTask;
        }
    }

    public sealed class LocalQueryHandler : IQueryHandler<LocalQuery, string>
    {
        private readonly HandledMessages _handledMessages;

        public LocalQueryHandler(HandledMessages handledMessages)
        {
            _handledMessages = handledMessages;
        }

        public Task<string> HandleAsync(LocalQuery query, CancellationToken cancellationToken = default)
        {
            _handledMessages.Messages.Add(query);
            return Task.FromResult("local");
        }
    }

    public sealed class LocalEventHandler : IEventHandler<LocalEvent>
    {
        private readonly HandledMessages _handledMessages;

        public LocalEventHandler(HandledMessages handledMessages)
        {
            _handledMessages = handledMessages;
        }

        public Task HandleAsync(LocalEvent @event, CancellationToken cancellationToken = default)
        {
            _handledMessages.Messages.Add(@event);
            return Task.CompletedTask;
        }
    }
}
