namespace Late4dTrain.Route66.Sagas;

// What the saga engine stores for one saga, in a single write, so the state and the messages a step sent can't get out of
// step with each other.
public class SagaRecord
{
    public SagaRecord(string? state, string? unsentMessages)
    {
        State = state;
        UnsentMessages = unsentMessages;
    }

    // The saga's state as JSON. Null once the saga has finished but its last messages haven't all been sent yet.
    public string? State { get; }

    // JSON written by the saga engine: messages a step sent that haven't gone out yet. Null when there are none.
    public string? UnsentMessages { get; }
}
