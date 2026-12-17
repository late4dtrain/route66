using Late4dTrain.Route66.DependencyInjection;
using Npgsql;

namespace Route66.Demo.Direct.Tickets;

internal static class TicketDemo
{
    public static void Register(Route66Builder routes, IConfiguration configuration)
    {
        var connection = configuration.GetConnectionString("DinnerTickets");
        if (string.IsNullOrWhiteSpace(connection))
        {
            throw new InvalidOperationException("Configure ConnectionStrings:DinnerTickets to run the inbox demo.");
        }

        routes.Services.AddSingleton(_ => NpgsqlDataSource.Create(connection));
        routes.UseDirect(direct =>
        {
            direct.Receive<RecordTicketCopy>().WithHandler<RecordTicketCopyHandler>();
            direct.Send<RecordTicketCopy>();
        });
        routes.UseInbox(inbox =>
        {
            inbox.For<RecordTicketCopy>();
            inbox.UsePostgreSqlStore(
                provider => provider.GetRequiredService<NpgsqlDataSource>().CreateConnection(),
                store => store.TableName = "route66_demo_inbox").EnsureCreated();
        });
    }
}
