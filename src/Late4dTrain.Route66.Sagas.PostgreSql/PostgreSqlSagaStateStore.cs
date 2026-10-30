using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;

namespace Late4dTrain.Route66.Sagas.PostgreSql;

// Keeps saga state in one PostgreSQL table, one row per saga, the state as jsonb, with a version counter that every
// update and delete checks. jsonb normalises the JSON text it returns, which the saga engine doesn't mind.
// Uses NpgsqlConnection, which Npgsql pools by connection string, rather than NpgsqlDataSource: on .NET 8 and later the
// latter's base class isn't the one this .NET Standard build was compiled against, so it fails to load.
public class PostgreSqlSagaStateStore : ISagaStateStore
{
    private readonly string _connectionString;
    private readonly string _table;

    public PostgreSqlSagaStateStore(PostgreSqlSagaStoreOptions options)
    {
        _connectionString = options.ConnectionString;
        _table = options.QualifiedTableName;
    }

    // Creates the table if it doesn't exist; run it as part of your database migrations.
    public static string GetCreateTableScript(PostgreSqlSagaStoreOptions options)
    {
        return $@"CREATE TABLE IF NOT EXISTS {options.QualifiedTableName} (
    saga_name varchar(200) NOT NULL,
    saga_key varchar(250) NOT NULL,
    state jsonb NOT NULL,
    version bigint NOT NULL,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    PRIMARY KEY (saga_name, saga_key)
);";
    }

    public async Task<StoredSagaState?> FindAsync(string sagaName, string sagaKey, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, $"SELECT state::text, version FROM {_table} WHERE saga_name = @saga_name AND saga_key = @saga_key", sagaName, sagaKey);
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
            $"INSERT INTO {_table} (saga_name, saga_key, state, version, created_at, updated_at) VALUES (@saga_name, @saga_key, @state, 1, now(), now())",
            sagaName,
            sagaKey);
        command.Parameters.Add(new NpgsqlParameter("state", NpgsqlDbType.Jsonb) { Value = state });

        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }
    }

    public async Task UpdateAsync(string sagaName, string sagaKey, string state, string version, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(
            connection,
            $"UPDATE {_table} SET state = @state, version = version + 1, updated_at = now() WHERE saga_name = @saga_name AND saga_key = @saga_key AND version = @version",
            sagaName,
            sagaKey);
        command.Parameters.Add(new NpgsqlParameter("state", NpgsqlDbType.Jsonb) { Value = state });
        command.Parameters.Add(new NpgsqlParameter("version", NpgsqlDbType.Bigint) { Value = ParseVersion(sagaName, sagaKey, version) });

        await ExpectOneRowAsync(command, sagaName, sagaKey, cancellationToken);
    }

    public async Task DeleteAsync(string sagaName, string sagaKey, string version, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, $"DELETE FROM {_table} WHERE saga_name = @saga_name AND saga_key = @saga_key AND version = @version", sagaName, sagaKey);
        command.Parameters.Add(new NpgsqlParameter("version", NpgsqlDbType.Bigint) { Value = ParseVersion(sagaName, sagaKey, version) });

        await ExpectOneRowAsync(command, sagaName, sagaKey, cancellationToken);
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        return connection;
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, string sagaName, string sagaKey)
    {
        var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add(new NpgsqlParameter("saga_name", NpgsqlDbType.Varchar) { Value = sagaName });
        command.Parameters.Add(new NpgsqlParameter("saga_key", NpgsqlDbType.Varchar) { Value = sagaKey });

        return command;
    }

    // No row changed: the saga was updated or deleted by another message since it was loaded.
    private static async Task ExpectOneRowAsync(NpgsqlCommand command, string sagaName, string sagaKey, CancellationToken cancellationToken)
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
