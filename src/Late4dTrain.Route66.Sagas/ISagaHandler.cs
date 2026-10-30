using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.Sagas;

// One step of a saga: what it does when TMessage arrives. A saga is a class implementing this once per message it
// handles; it keeps nothing in fields, because its state is loaded into the context before each step and saved after.
public interface ISagaHandler<TState, in TMessage>
    where TState : class, new()
    where TMessage : IMessage
{
    Task HandleAsync(ISagaContext<TState, TMessage> context, CancellationToken cancellationToken = default);
}
