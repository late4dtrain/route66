using Late4dTrain.Route66.Recovery.PostgreSql;

namespace Late4dTrain.Route66.DependencyInjection;

public static class PostgreSqlRecoveryExtensions
{
    public static void UsePostgreSqlStore(this Route66RecoveryOptions options, string connectionString, string tableName = "route66_recovery") =>
        options.UseStore(new PostgreSqlRecoveryStore(connectionString, tableName));
}
