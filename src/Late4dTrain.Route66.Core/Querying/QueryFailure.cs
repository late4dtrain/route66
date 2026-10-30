namespace Late4dTrain.Route66.Querying;

// The data of a failed answer, serialized with the answering application's serializer: what went wrong, but never the
// stack trace, which stays in the answering application's logs.
public sealed class QueryFailure
{
    public QueryFailure(string errorType, string message)
    {
        ErrorType = errorType;
        Message = message;
    }

    // The exception's full type name, or QueryAnswers.RejectedErrorType.
    public string ErrorType { get; }
    public string Message { get; }
}
