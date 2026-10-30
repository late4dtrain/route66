using System;
using System.Data;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace Late4dTrain.Route66.Sagas.SqlServer;

// Keeps saga state in one SQL Server table, one row per saga, with a version counter that every update and delete checks.
public class SqlServerSagaStateStore : ISagaStateStore
{
    // Violations of a primary key or unique index: the saga was inserted by another message first.
    private const int PrimaryKeyViolation = 2627;
    private const int UniqueIndexViolation = 2601;

    private const int SagaNameLength = 200;
    private const int SagaKeyLength = 250;

    private readonly string _connectionString;
    private readonly string _table;

    public SqlServerSagaStateStore(SqlServerSagaStoreOptions options)
    {
        _connectionString = options.ConnectionString;
        _table = options.QualifiedTableName;
    }

    // Creates the table if it doesn't exist; run it as part of your database migrations. The primary key fits SQL Server's
    // 900-byte limit: saga names up to 200 characters and keys up to 250.
    public static string GetCreateTableScript(SqlServerSagaStoreOptions options)
    {
        var table = options.QualifiedTableName;

        return $@"IF OBJECT_ID(N'{table.Replace("'", "''")}', N'U') IS NULL
CREATE TABLE {table} (
    [SagaName] NVARCHAR({SagaNameLength}) NOT NULL,
    [SagaKey] NVARCHAR({SagaKeyLength}) NOT NULL,
    [State] NVARCHAR(MAX) NOT NULL,
    [Version] BIGINT NOT NULL,
    [CreatedAt] DATETIME2 NOT NULL,
    [UpdatedAt] DATETIME2 NOT NULL,
    CONSTRAINT [PK_{options.TableName.Replace("]", "]]")}] PRIMARY KEY ([SagaName], [SagaKey])
);";
    }

    public async Task<StoredSagaState?> FindAsync(string sagaName, string sagaKey, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, $"SELECT [State], [Version] FROM {_table} WHERE [SagaName] = @SagaName AND [SagaKey] = @SagaKey", sagaName, sagaKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        return await reader.ReadAsync(cancellationToken)
            ? new StoredSagaState(reader.GetString(0), reader.GetInt64(1).ToString(CultureInfo.InvariantCulture))
            : null;
    }

    public async Task InsertAsync(string sagaName, string sagaKey, string state, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(
            connection,
            $"INSERT INTO {_table} ([SagaName], [SagaKey], [State], [Version], [CreatedAt], [UpdatedAt]) VALUES (@SagaName, @SagaKey, @State, 1, SYSUTCDATETIME(), SYSUTCDATETIME())",
            sagaName,
            sagaKey);
        command.Parameters.Add("@State", SqlDbType.NVarChar, -1).Value = state;

        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException exception) when (exception.Number is PrimaryKeyViolation or UniqueIndexViolation)
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }
    }

    public async Task UpdateAsync(string sagaName, string sagaKey, string state, string version, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(
            connection,
            $"UPDATE {_table} SET [State] = @State, [Version] = [Version] + 1, [UpdatedAt] = SYSUTCDATETIME() WHERE [SagaName] = @SagaName AND [SagaKey] = @SagaKey AND [Version] = @Version",
            sagaName,
            sagaKey);
        command.Parameters.Add("@State", SqlDbType.NVarChar, -1).Value = state;
        command.Parameters.Add("@Version", SqlDbType.BigInt).Value = ParseVersion(sagaName, sagaKey, version);

        await ExpectOneRowAsync(command, sagaName, sagaKey, cancellationToken);
    }

    public async Task DeleteAsync(string sagaName, string sagaKey, string version, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(
            connection,
            $"DELETE FROM {_table} WHERE [SagaName] = @SagaName AND [SagaKey] = @SagaKey AND [Version] = @Version",
            sagaName,
            sagaKey);
        command.Parameters.Add("@Version", SqlDbType.BigInt).Value = ParseVersion(sagaName, sagaKey, version);

        await ExpectOneRowAsync(command, sagaName, sagaKey, cancellationToken);
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        return connection;
    }

    private static SqlCommand Command(SqlConnection connection, string sql, string sagaName, string sagaKey)
    {
        var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@SagaName", SqlDbType.NVarChar, SagaNameLength).Value = sagaName;
        command.Parameters.Add("@SagaKey", SqlDbType.NVarChar, SagaKeyLength).Value = sagaKey;

        return command;
    }

    // No row changed: the saga was updated or deleted by another message since it was loaded.
    private static async Task ExpectOneRowAsync(SqlCommand command, string sagaName, string sagaKey, CancellationToken cancellationToken)
    {
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }
    }

    // A version this store didn't hand out can't match any row.
    private static long ParseVersion(string sagaName, string sagaKey, string version)
    {
        return long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : throw new SagaConflictException(sagaName, sagaKey);
    }
}
