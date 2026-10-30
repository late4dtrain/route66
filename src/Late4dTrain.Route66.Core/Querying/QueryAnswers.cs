namespace Late4dTrain.Route66.Querying;

// How the answer to a query sent over a broker is told apart from other messages: its CloudEvents type is the query's,
// followed by ".answered" when it carries the result, or ".failed" when the query couldn't be answered. Its causation id
// is the query's message id, which is how the sender matches it to the query it's waiting on.
public static class QueryAnswers
{
    public const string AnsweredSuffix = ".answered";
    public const string FailedSuffix = ".failed";

    // The error type of a failed answer to a query the answering application couldn't read, or doesn't receive.
    public const string RejectedErrorType = "route66.rejected";

    public static string AnsweredType(string queryTypeName)
    {
        return queryTypeName + AnsweredSuffix;
    }

    public static string FailedType(string queryTypeName)
    {
        return queryTypeName + FailedSuffix;
    }
}
