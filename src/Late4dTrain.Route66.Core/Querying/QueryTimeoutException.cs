namespace Late4dTrain.Route66.Querying;

// Thrown on reply timeout or expiry of an explicit total query budget. A timeout cannot establish
// whether a broker accepted the query or whether a handler executed.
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
