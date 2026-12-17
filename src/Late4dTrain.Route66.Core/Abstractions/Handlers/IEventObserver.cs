using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.Abstractions.Handlers;

/// <summary>Optional scoped validation or telemetry inside one named event callback. Dispatch owns invocation and settlement.</summary>
public interface IEventObserver<T> where T : IEvent
{
    Task BeforeAsync(IMessageContext<T> context, CancellationToken token);
}
