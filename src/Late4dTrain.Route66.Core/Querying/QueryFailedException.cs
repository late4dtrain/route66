namespace Late4dTrain.Route66.Querying;

// Thrown by QueryAsync when the application that received the query sent back a failure instead of a result: its
// handler threw, or it couldn't read the query. The answering application logs the details.
public class QueryFailedException : Exception
{
    public QueryFailedException(Type queryType, string messageId, string answeredBy, string errorType, string errorMessage)
        : base($"{queryType.FullName} {messageId} failed in {answeredBy}: {errorType}: {errorMessage}")
    {
        QueryType = queryType;
        MessageId = messageId;
        AnsweredBy = answeredBy;
        ErrorType = errorType;
        ErrorMessage = errorMessage;
    }

    public Type QueryType { get; }

    // The query's message id, which the answering application's logs carry too.
    public string MessageId { get; }

    // The CloudEvents source of the application that answered.
    public string AnsweredBy { get; }

    // The full type name of the exception its handler threw, or QueryAnswers.RejectedErrorType.
    public string ErrorType { get; }
    public string ErrorMessage { get; }
}
