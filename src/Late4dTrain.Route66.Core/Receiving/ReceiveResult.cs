namespace Late4dTrain.Route66.Receiving;

// Whether a received message was handled, or can never be and should be rejected (dead-lettered where the broker can).
public class ReceiveResult
{
    private ReceiveResult(string? rejectionReason)
    {
        RejectionReason = rejectionReason;
    }

    public static ReceiveResult Handled { get; } = new(null);

    public bool IsHandled => RejectionReason is null;

    public string? RejectionReason { get; }

    public static ReceiveResult Rejected(string reason)
    {
        return new ReceiveResult(reason);
    }
}
