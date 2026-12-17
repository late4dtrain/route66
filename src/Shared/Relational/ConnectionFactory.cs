using System;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace Late4dTrain.Route66.Relational;

internal static class ConnectionFactory
{
    // Each factory call transfers ownership, even if the connection already happens to be open.
    public static async Task<TConnection> OpenAsync<TConnection>(Func<DbConnection> factory, CancellationToken token)
        where TConnection : DbConnection
    {
        token.ThrowIfCancellationRequested();
        var connection = factory() ?? throw new InvalidOperationException("The connection factory returned null.");
        try
        {
            if (connection is not TConnection typed)
            {
                throw new InvalidOperationException($"The connection factory must return a {typeof(TConnection).FullName}.");
            }

            token.ThrowIfCancellationRequested();
            if (typed.State != ConnectionState.Open)
            {
                await typed.OpenAsync(token);
            }

            token.ThrowIfCancellationRequested();
            return typed;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
