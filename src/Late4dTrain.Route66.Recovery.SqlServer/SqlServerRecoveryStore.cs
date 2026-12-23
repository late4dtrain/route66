using Late4dTrain.Route66.Recovery.Relational;
using Microsoft.Data.SqlClient;

namespace Late4dTrain.Route66.Recovery.SqlServer;

public sealed class SqlServerRecoveryStore : IRecoveryStore, IRecoveryWorkQuery, IRecoveryEndpointQuery
{
    private readonly RecoveryTable _table;

    public SqlServerRecoveryStore(string connectionString, string tableName = "route66_recovery")
    {
        if (string.IsNullOrWhiteSpace(connectionString)) throw new ArgumentException("Supply a database connection.", nameof(connectionString));
        _table = new RecoveryTable(() => new SqlConnection(connectionString), tableName);
    }

    /// <summary>Supply a fresh closed connection per operation. The store opens and disposes each connection.</summary>
    public SqlServerRecoveryStore(Func<SqlConnection> connectionFactory, string tableName = "route66_recovery")
    {
        if (connectionFactory is null) throw new ArgumentNullException(nameof(connectionFactory));
        _table = new RecoveryTable(() => connectionFactory() ??
            throw new InvalidOperationException("The SQL Server recovery connection factory returned null."), tableName);
    }

    public bool IsDurable => true;
    public Task InitializeAsync(CancellationToken token) => _table.InitializeAsync(token);
    public Task<IReadOnlyList<RecoveryIndex>> ScanQuarantinedAsync(string owner, string endpointId, string? after,
        int limit, CancellationToken token) => _table.ScanQuarantinedAsync(owner, endpointId, after, limit, token);
    public Task<IReadOnlyList<RecoveryWorkGroup>> ReadWorkAsync(string owner, long now, CancellationToken token) =>
        _table.ReadWorkAsync(owner, now, token);
    public Task<RecoveryRow?> FindAsync(string owner, string key, CancellationToken token) => _table.FindAsync(owner, key, token);
    public Task<RecoveryRow?> FindEndpointAsync(string owner, string endpointId, string key, string? quarantineRevision,
        CancellationToken token) => _table.FindEndpointAsync(owner, endpointId, key, quarantineRevision, token);
    public Task<bool> TryWriteAsync(RecoveryRow row, string? expectedRevision, long? leaseCutoff, CancellationToken token) =>
        _table.TryWriteAsync(row, expectedRevision, leaseCutoff, token);
    public Task<IReadOnlyList<RecoveryIndex>> ScanAsync(string owner, RecoveryScan scan, long now, string? after, int limit, CancellationToken token) =>
        _table.ScanAsync(owner, scan, now, after, limit, token);
    public Task<bool> TryPurgeAsync(string owner, string key, string revision, long now, CancellationToken token) =>
        _table.TryPurgeAsync(owner, key, revision, now, token);
}
