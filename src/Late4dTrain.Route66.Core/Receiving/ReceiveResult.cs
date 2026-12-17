using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Receiving;

// Whether a received message was handled, or can never be and should be rejected (dead-lettered where the broker can),
// and for a query, the answer to send back to the application that asked.
public class ReceiveResult
{
    private ReceiveResult(string? rejectionReason, MessageEnvelope? answer)
    {
        RejectionReason = rejectionReason;
        Answer = answer;
    }

    public static ReceiveResult Handled { get; } = new(null, null);
    public static ReceiveResult Filtered { get; } = new(null, null);
    public bool IsFiltered => ReferenceEquals(this, Filtered);

    public bool IsHandled => RejectionReason is null;

    public string? RejectionReason { get; }

    // For a query, its answer: the result, or the failure when its handler threw. A rejected message has a failed answer
    // too when it may be a query. The broker sends it where the message says to, if it says.
    public MessageEnvelope? Answer { get; }

    public static ReceiveResult Rejected(string reason, MessageEnvelope? answer = null)
    {
        return new ReceiveResult(reason, answer);
    }

    public static ReceiveResult Answered(MessageEnvelope answer)
    {
        return new ReceiveResult(null, answer);
    }
}
