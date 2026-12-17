using Late4dTrain.Route66.DependencyInjection;
using Route66.Demo.ServiceBus.Contracts;

namespace Route66.Demo.ServiceBus.Api;

internal static class DinnerSubscriptions
{
    public const string Board = "order-board";
    public const string Notifications = "notifications";

    public static void AddDinnerSubscriptions(this Route66Builder routes)
    {
        foreach (var name in new[] { Board, Notifications })
        {
            routes.EventContract<DinnerIsReady>(name, policy =>
            {
                policy.StrictIdentity = true;
                policy.Alias("com.late4dtrain.dinners.dinner_is_ready.v1");
                policy.Validate(message => message.DinnerId != Guid.Empty &&
                    !string.IsNullOrWhiteSpace(message.Dish) && message.Version > 0);
            });
        }
        routes.UseInbox(options =>
        {
            options.ForEndpoint(Board);
            options.ForEndpoint(Notifications);
            options.UseInMemoryStore();
        });
        routes.UseRecovery(options =>
        {
            // Demo only. A process restart loses pending retries and the local board.
            options.UseInMemoryStoreForTests();
            options.Policy.InitialDelay = TimeSpan.FromSeconds(5);
            options.Policy.PollInterval = TimeSpan.FromSeconds(1);
            options.Policy.JitterRatio = 0;
            options.Policy.MaxAttempts = 3;
        });
    }
}
