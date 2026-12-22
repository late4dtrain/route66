using Late4dTrain.Route66.Recovery.SqlServer;
using Microsoft.Data.SqlClient;

namespace Late4dTrain.Route66.DependencyInjection;

public static class SqlServerRecoveryExtensions
{
    public static void UseSqlServerStore(this Route66RecoveryOptions options, string connectionString, string tableName = "route66_recovery") =>
        options.UseStore(new SqlServerRecoveryStore(connectionString, tableName));

    /// <summary>Register a factory that supplies a new closed SQL connection per operation.</summary>
    public static void UseSqlServerStore(this Route66RecoveryOptions options, Func<SqlConnection> connectionFactory, string tableName = "route66_recovery") =>
        options.UseStore(new SqlServerRecoveryStore(connectionFactory, tableName));
}
