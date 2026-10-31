using System;

namespace Late4dTrain.Route66.Receiving;

/// <summary>
/// Tells a brokered receive to dead-letter this message instead of retrying the handler.
/// </summary>
public sealed class DeadLetterMessageException : Exception
{
    public DeadLetterMessageException(string message)
        : base(message)
    {
    }

    public DeadLetterMessageException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
