using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.Querying;

// Recognises queries among message types known only at run time, such as those a broker's routes name.
public static class QueryTypes
{
    // Whether messageType is a query, and if so, what it returns: the TResult of its IQuery<TResult>.
    public static bool TryGetResultType(Type messageType, out Type resultType)
    {
        foreach (var interfaceType in messageType.GetInterfaces())
        {
            if (interfaceType.IsGenericType && interfaceType.GetGenericTypeDefinition() == typeof(IQuery<>))
            {
                resultType = interfaceType.GetGenericArguments()[0];
                return true;
            }
        }

        resultType = typeof(void);
        return false;
    }

    // The same, for a type that has to be a query; whatName says where it came from, for the error.
    public static Type GetResultType(Type queryType, string whatName)
    {
        if (!TryGetResultType(queryType, out var resultType))
        {
            throw new InvalidOperationException($"{whatName} has to be a query, an IQuery<TResult>; {queryType.FullName} isn't.");
        }

        return resultType;
    }
}
