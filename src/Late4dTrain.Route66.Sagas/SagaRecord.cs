namespace Late4dTrain.Route66.Sagas;

// What the saga engine stores for one saga, in a single write, so the state, the messages a step sent, and the record of
// which messages were handled can't get out of step with each other.
public class SagaRecord
{
    public SagaRecord(string? state, string? unsentMessages, string? handledMessageIds)
    {
        State = state;
        UnsentMessages = unsentMessages;
        HandledMessageIds = handledMessageIds;
    }

    // The saga's state as JSON. Null once it has finished or been cancelled but its last messages haven't all been sent yet.
    public string? State { get; }

    // JSON written by the saga engine: messages a step sent that haven't gone out yet. Null when there are none.
    public string? UnsentMessages { get; }

    // JSON written by the saga engine: the IDs of the messages the saga handled most recently, to recognise one that is
    // delivered again. Null before the first is recorded.
    public string? HandledMessageIds { get; }
}
