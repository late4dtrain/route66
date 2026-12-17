using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Messaging;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Route66.Demo.Direct.Tickets;

[ApiController]
[Route("dinners/{dinnerId:guid}/ticket-copies/{requestId:guid}")]
public sealed class TicketCopiesController(ICommandRouter commands, NpgsqlDataSource database) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> RecordCopy(Guid dinnerId, Guid requestId, CancellationToken token)
    {
        // A normal Direct send has a new ID each time. Repeating an HTTP request here
        // deliberately repeats its delivery identity, even after a process restart.
        var id = $"ticket-copy:{dinnerId:N}:{requestId:N}";
        var metadata = new MessageMetadata(id, MessageScope.Current?.CorrelationId ?? id, null);
        using (MessageScope.BeginSendingAs(metadata))
        {
            await commands.SendAsync(new RecordTicketCopy(dinnerId), token);
        }

        // An independent read after dispatch can only see committed changes.
        await using var read = database.CreateCommand("SELECT copies FROM public.route66_demo_tickets WHERE dinner_id = @id");
        read.Parameters.AddWithValue("id", dinnerId);
        var copies = await read.ExecuteScalarAsync(token);
        return Ok(new { dinnerId, requestId, copies });
    }
}
