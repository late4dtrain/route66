using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Route66.Demo.InProcess.DataStores;
using Route66.Demo.InProcess.Handlers;
using Route66.Demo.InProcess.Messages;
using Route66.Demo.InProcess.Sagas;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

// Replace the in-memory implementation here when the application needs persistent data.
builder.Services.AddSingleton<IDinnerDataStore, InMemoryDinnerDataStore>();
builder.Services.AddControllers();

builder.Services.AddRoute66(route66 =>
{
    route66.Source = new Uri("https://late4dtrain.com/demo/inprocess");

    route66.UseInProcess(inProcess =>
    {
        inProcess.Receive<OrderDinner>().WithHandler<OrderDinnerHandler>().FromLocal();
        inProcess.Receive<CookDinner>().WithHandler<CookDinnerHandler>().FromLocal();
        inProcess.Receive<ServeDinner>().WithHandler<ServeDinnerHandler>().FromLocal();
        inProcess.Receive<GetDinner>().WithHandler<GetDinnerHandler>().FromLocal();
        inProcess.Receive<DinnerOrdered>().WithHandler<DinnerBoardProjection>().FromLocal();
        inProcess.Receive<DinnerCooked>().WithHandler<DinnerBoardProjection>().FromLocal();
        inProcess.Receive<DinnerServed>().WithHandler<DinnerBoardProjection>().FromLocal();
        inProcess.Receive<DinnerReviewed>()
            .WithHandler<DinnerBoardProjection>()
            .WithHandler<ChefHandler>()
            .FromLocal();

        // The saga mapping below registers this command's handler.
        inProcess.Receive<CheckOnDinner>().FromLocal();
    });

    route66.UseSagas(sagas =>
    {
        // State is lost when the demo stops; see the Sagas guide for durable stores.
        sagas.UseInMemoryStore();
        sagas.Add<DinnerSaga, DinnerSagaState>()
            .Named(DinnerSaga.Name)
            .StartsWith<DinnerOrdered>(message => message.DinnerId)
            .ContinuesWith<DinnerCooked>(message => message.DinnerId)
            .ContinuesWith<DinnerServed>(message => message.DinnerId)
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
