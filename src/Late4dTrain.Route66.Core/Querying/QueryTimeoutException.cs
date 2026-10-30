namespace Late4dTrain.Route66.Querying;

// Thrown by QueryAsync when no answer to a query sent over a broker arrives in time: nothing receives from its queue,
// or the answer took longer than the route's query timeout. The query expires from the queue at the same time, so it
// isn't answered after the caller has stopped waiting.
public class QueryTimeoutException : TimeoutException
{
    public QueryTimeoutException(Type queryType, string messageId, string destinationName, TimeSpan timeout)
        : base($"No answer to {queryType.FullName} {messageId} from {destinationName} within {timeout}.")
    {
        QueryType = queryType;
        MessageId = messageId;
        DestinationName = destinationName;
        Timeout = timeout;
    }

    public Type QueryType { get; }
    public string MessageId { get; }
    public string DestinationName { get; }
    public TimeSpan Timeout { get; }
}
