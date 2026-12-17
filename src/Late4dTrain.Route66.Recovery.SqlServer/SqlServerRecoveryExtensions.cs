using Late4dTrain.Route66.Recovery.SqlServer;

namespace Late4dTrain.Route66.DependencyInjection;

public static class SqlServerRecoveryExtensions
{
    public static void UseSqlServerStore(this Route66RecoveryOptions options, string connectionString, string tableName = "route66_recovery") =>
        options.UseStore(new SqlServerRecoveryStore(connectionString, tableName));
}
