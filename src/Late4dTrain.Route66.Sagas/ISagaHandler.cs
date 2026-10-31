using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.Sagas;

// Shared step contract inherited by each lifecycle-specific saga handler interface. Saga state is loaded into the
// context before each step and saved after it.
public interface ISagaHandler<TState, in TMessage>
    where TState : class, new()
    where TMessage : IMessage
{
    Task HandleAsync(ISagaContext<TState, TMessage> context, CancellationToken cancellationToken = default);
}
