using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.InProcess.Tests.Scanning;

// Everything RegisterHandlersFromAssembly finds when it scans this assembly.
public static class ScanTargets
{
    public sealed record LocalCommand(Guid Id) : ICommand;

    public sealed record LocalQuery(Guid Id) : IQuery<string>;

    public sealed record LocalEvent(Guid Id) : IEvent;

    // Handled by another service over a broker, so this assembly has no handlers for them.
    public sealed record RemoteCommand(Guid Id) : ICommand;

    public sealed record RemoteEvent(Guid Id) : IEvent;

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

        public Task HandleAsync(IMessageContext<LocalCommand> context, CancellationToken cancellationToken = default)
        {
            _handledMessages.Messages.Add(context.Message);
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

        public Task<string> HandleAsync(IQueryContext<LocalQuery> context, CancellationToken cancellationToken = default)
        {
            _handledMessages.Messages.Add(context.Query);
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

        public Task HandleAsync(IMessageContext<LocalEvent> context, CancellationToken cancellationToken = default)
        {
            _handledMessages.Messages.Add(context.Message);
            return Task.CompletedTask;
        }
    }
}
