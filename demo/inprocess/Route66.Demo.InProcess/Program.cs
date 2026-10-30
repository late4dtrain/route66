using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Route66.Demo.InProcess;
using Route66.Demo.InProcess.Handlers;
using Route66.Demo.InProcess.Messages;
using Route66.Demo.InProcess.Sagas;

var builder = WebApplication.CreateBuilder(args);

// Keeps the console readable: each log line then shows just Route66's scope, the message being handled and its
// conversation. A real application would usually keep trace IDs in its logs.
builder.Logging.Configure(logging => logging.ActivityTrackingOptions = ActivityTrackingOptions.None);

builder.Services.AddSingleton<DinnerBoard>();

// Handlers go into the container. Commands and queries need exactly one each, events any number.
builder.Services.AddTransient<ICommandHandler<OrderDinner>, OrderDinnerHandler>();
builder.Services.AddTransient<ICommandHandler<CookDinner>, CookDinnerHandler>();
builder.Services.AddTransient<ICommandHandler<ServeDinner>, ServeDinnerHandler>();
builder.Services.AddTransient<IQueryHandler<GetDinner, DinnerView?>, GetDinnerHandler>();
builder.Services.AddTransient<IEventHandler<DinnerOrdered>, DinnerBoardProjection>();
builder.Services.AddTransient<IEventHandler<DinnerCooked>, DinnerBoardProjection>();
builder.Services.AddTransient<IEventHandler<DinnerServed>, DinnerBoardProjection>();
builder.Services.AddTransient<IEventHandler<DinnerReviewed>, DinnerBoardProjection>();
builder.Services.AddTransient<IEventHandler<DinnerReviewed>, ChefHandler>();

builder.Services.AddRoute66(route66 =>
{
    route66.Source = new Uri("https://late4dtrain.com/demo/inprocess");

    route66.UseInProcess(inProcess =>
    {
        // Every message a handler in this assembly handles…
        inProcess.RegisterHandlersFromAssembly(typeof(Program).Assembly);

        // …and the one only the saga handles.
        inProcess.RegisterHandlersFor<CheckOnDinner>();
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

app.MapDinnerEndpoints();

app.Run();
