using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Inbox;

namespace Route66.Demo.Direct.Tickets;

public sealed record RecordTicketCopy(Guid DinnerId) : ICommand;

public sealed class RecordTicketCopyHandler(IInboxSession session) : ICommandHandler<RecordTicketCopy>
{
    public async Task HandleAsync(IMessageContext<RecordTicketCopy> context, CancellationToken token)
    {
        // This write increments on every execution. The inbox receipt prevents a retry
        // of the same delivery from adding another copy.
        await using var command = session.Connection.CreateCommand();
        command.Transaction = session.Transaction;
        command.CommandText = """
            INSERT INTO public.route66_demo_tickets (dinner_id, copies) VALUES (@id, 1)
            ON CONFLICT (dinner_id) DO UPDATE SET copies = route66_demo_tickets.copies + 1
            """;
        var id = command.CreateParameter();
        id.ParameterName = "@id";
        id.Value = context.Message.DinnerId;
        command.Parameters.Add(id);
        await command.ExecuteNonQueryAsync(token);
    }
}
