using System.Data.Common;
using Late4dTrain.Route66.DependencyInjection;

namespace Late4dTrain.Route66.Inbox.Tests;

public sealed class PostgreSqlRegistrationTests : RelationalRegistrationTests
{
    protected override void Register(Route66Builder routes, bool useOutbox, Func<IServiceProvider, DbConnection>? factory,
        string? explicitConnection)
    {
        if (useOutbox)
        {
            routes.UseOutbox(options =>
            {
                _ = factory is null ? options.UsePostgreSqlStore()
                    : options.UsePostgreSqlStore(factory, explicitConnection is null ? null : store => store.ConnectionString = explicitConnection);
            });
        }
        else
        {
            routes.UseInbox(options =>
            {
                _ = factory is null ? options.UsePostgreSqlStore()
                    : options.UsePostgreSqlStore(factory, explicitConnection is null ? null : store => store.ConnectionString = explicitConnection);
            });
        }
    }
}
