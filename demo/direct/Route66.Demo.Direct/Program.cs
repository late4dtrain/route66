using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Route66.Demo.Direct.DataStores;
using Route66.Demo.Direct.Handlers;
using Route66.Demo.Direct.Messages;
using Route66.Demo.Direct.Sagas;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

// Replace the in-memory implementation here when the application needs persistent data.
builder.Services.AddSingleton<IDinnerDataStore, InMemoryDinnerDataStore>();
builder.Services.AddControllers();

builder.Services.AddRoute66(route66 =>
{
    route66.Source = new Uri("https://late4dtrain.com/demo/direct");

    route66.UseDirect(direct =>
    {
        direct.Receive<OrderDinner>().WithHandler<OrderDinnerHandler>();
        direct.Receive<CookDinner>().WithHandler<CookDinnerHandler>();
        direct.Receive<ServeDinner>().WithHandler<ServeDinnerHandler>();
        direct.Receive<GetDinner>().WithHandler<GetDinnerHandler>();
        direct.Receive<DinnerOrdered>().WithHandler<DinnerBoardProjection>();
        direct.Receive<DinnerCooked>().WithHandler<DinnerBoardProjection>();
        direct.Receive<DinnerServed>().WithHandler<DinnerBoardProjection>();
        direct.Receive<DinnerReviewed>()
            .WithHandler<DinnerBoardProjection>()
            .WithHandler<ChefHandler>();
        direct.Receive<CheckOnDinner>();

        direct.Send<OrderDinner>();
        direct.Send<CookDinner>();
        direct.ScheduleSend<ServeDinner>();
        direct.Query<GetDinner>();
        direct.Publish<DinnerOrdered>();
        direct.SchedulePublish<DinnerCooked>();
        direct.Publish<DinnerServed>();
        direct.Publish<DinnerReviewed>();
        direct.ScheduleSend<CheckOnDinner>();
    });

#if POSTGRESQL_INBOX_DEMO
    Route66.Demo.Direct.Tickets.TicketDemo.Register(route66, builder.Configuration);
#endif

    route66.UseSagas(sagas =>
    {
        // State is lost when the demo stops; see the Sagas guide for durable stores.
        sagas.UseInMemoryStore();
        sagas.Add<DinnerSaga, DinnerSagaState>()
            .Named(DinnerSaga.Name)
            .StartsWith<DinnerOrdered>(message => message.DinnerId)
            .ContinuesWith<DinnerCooked>(message => message.DinnerId)
            .EndsWith<DinnerServed>(message => message.DinnerId)
            .ContinuesWith<CheckOnDinner>(message => message.DinnerId);
    });
});

var app = builder.Build();

// Everything a request sends joins one conversation: the caller's X-Correlation-Id, or a new one. Every message in it,
// down to the scheduled ones, carries that ID, and so does every log written while handling them.
app.Use(async (context, next) =>
{
    var correlationId = context.Request.Headers["X-Correlation-Id"].FirstOrDefault() ?? Guid.NewGuid().ToString();
    context.Response.Headers["X-Correlation-Id"] = correlationId;

    using (MessageScope.BeginConversation(correlationId))
    {
        await next(context);
    }
});

app.MapControllers();

app.Run();
