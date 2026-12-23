internal static class Probe
{
    public const string CheckTarget = """
        SET NOCOUNT ON;
        SET XACT_ABORT ON;
        IF ISNULL(CONVERT(int, SERVERPROPERTY('EngineEdition')), 0) <> 5
           OR ISNULL(CONVERT(nvarchar(128), SERVERPROPERTY('Edition')), '') <> 'SQL Azure'
           OR ISNULL(CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')), '') NOT IN (@host, @server)
           OR DB_NAME() <> 'route66_tests'
            THROW 51001, 'Unexpected Azure SQL deployment', 1;
        -- Both runner rules are present. Successful login alone cannot verify which route was used.
        IF ISNULL(CONVERT(varchar(48), CONNECTIONPROPERTY('client_net_address')), '') <> @expectedIp
            THROW 51011, 'Unexpected Azure SQL client route', 1;

        """;

    public static string Setup(Guid setup, Guid runtime, Guid schema)
    {
        if (runtime == Guid.Empty || schema == Guid.Empty || runtime == schema || setup == runtime || setup == schema)
            throw new InvalidOperationException("The SQL identities must be distinct.");

        // SQL external application users use the client GUID in SQL's uniqueidentifier
        // byte order. Only fixed identifiers and hex-encoded GUIDs enter this batch.
        var runtimeSid = Convert.ToHexString(runtime.ToByteArray());
        var schemaSid = Convert.ToHexString(schema.ToByteArray());
        return $"""
            IF USER_NAME() <> N'dbo' THROW 51002, 'Expected the Entra administrator', 1;
            BEGIN TRANSACTION;
            IF DATABASE_PRINCIPAL_ID(N'route66_runtime') IS NULL
                CREATE USER [route66_runtime] WITH SID = 0x{runtimeSid}, TYPE = E;
            IF DATABASE_PRINCIPAL_ID(N'route66_schema') IS NULL
                CREATE USER [route66_schema] WITH SID = 0x{schemaSid}, TYPE = E;
            IF NOT EXISTS (SELECT 1 FROM sys.database_principals
                           WHERE name = N'route66_runtime' AND type = 'E' AND sid = 0x{runtimeSid})
               OR NOT EXISTS (SELECT 1 FROM sys.database_principals
                              WHERE name = N'route66_schema' AND type = 'E' AND sid = 0x{schemaSid})
                THROW 51003, 'Unexpected contained identity', 1;

            ALTER USER [route66_schema] WITH DEFAULT_SCHEMA = [dbo];
            IF OBJECT_ID(N'dbo.route66_runtime_probe', N'U') IS NULL
                CREATE TABLE dbo.route66_runtime_probe (id uniqueidentifier NOT NULL PRIMARY KEY, value int NOT NULL);
            GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::dbo.route66_runtime_probe TO [route66_runtime];

            GRANT CREATE TABLE, CREATE SCHEMA, SHOWPLAN TO [route66_schema];
            GRANT SELECT, INSERT, UPDATE, DELETE, ALTER ON SCHEMA::dbo TO [route66_schema];
            COMMIT;
            """;
    }

    public const string CheckUser = """
        IF USER_NAME() <> @username OR NOT EXISTS (
            SELECT 1 FROM sys.database_principals
            WHERE principal_id = USER_ID() AND type = 'E' AND sid = CONVERT(varbinary(16), @client))
            THROW 51004, 'Unexpected SQL principal', 1;
        IF EXISTS (SELECT 1 FROM sys.fn_my_permissions(NULL, 'DATABASE')
                   WHERE permission_name IN ('CONTROL', 'ALTER', 'TAKE OWNERSHIP',
                                             'ALTER ANY USER', 'ALTER ANY ROLE', 'IMPERSONATE ANY USER',
                                             'ALTER ANY SCHEMA', 'SELECT', 'INSERT', 'UPDATE', 'DELETE', 'EXECUTE'))
           OR EXISTS (SELECT 1 FROM sys.database_role_members WHERE member_principal_id = USER_ID())
           OR EXISTS (
               -- A retry can encounter an existing SID. Reject additional direct grants,
               -- including column grants, even when the expected operations still work.
               SELECT 1 FROM sys.database_permissions
               WHERE grantee_principal_id = USER_ID() AND (state = 'W' OR state = 'G' AND NOT (
                   (class = 0 AND permission_name = 'CONNECT')
                   OR (@username = N'route66_runtime' AND class = 1 AND minor_id = 0
                       AND major_id = ISNULL(OBJECT_ID(N'dbo.route66_runtime_probe', N'U'), -1)
                       AND permission_name IN ('SELECT', 'INSERT', 'UPDATE', 'DELETE'))
                   OR (@username = N'route66_schema' AND (
                       (class = 0 AND permission_name IN ('CREATE TABLE', 'CREATE SCHEMA', 'SHOWPLAN'))
                       OR (class = 3 AND major_id = ISNULL(SCHEMA_ID(N'dbo'), -1)
                           AND permission_name IN ('SELECT', 'INSERT', 'UPDATE', 'DELETE', 'ALTER'))
                   ))
               ))
           )
            THROW 51005, 'Excess database rights', 1;

        """;

    public const string Schema = """
        IF ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE SCHEMA'), 0) <> 1
           OR ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'SHOWPLAN'), 0) <> 1
            THROW 51006, 'Missing test permissions', 1;
        BEGIN TRANSACTION;
        CREATE TABLE dbo.route66_schema_probe (id int NOT NULL PRIMARY KEY);
        INSERT INTO dbo.route66_schema_probe VALUES (1);
        DROP TABLE dbo.route66_schema_probe;
        ROLLBACK;
        """;

    public const string Runtime = """
        IF ISNULL(HAS_PERMS_BY_NAME(N'dbo', 'SCHEMA', 'ALTER'), 1) <> 0
           OR EXISTS (SELECT 1 FROM sys.fn_my_permissions(N'dbo', 'SCHEMA')
                      WHERE permission_name IN ('SELECT', 'INSERT', 'UPDATE', 'DELETE', 'EXECUTE', 'CONTROL'))
           OR ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE TABLE'), 1) <> 0
           OR ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE SCHEMA'), 1) <> 0
            THROW 51007, 'Runtime may not mutate the schema', 1;
        BEGIN TRANSACTION;
        DECLARE @id uniqueidentifier = NEWID();
        INSERT INTO dbo.route66_runtime_probe VALUES (@id, 1);
        UPDATE dbo.route66_runtime_probe SET value = 2 WHERE id = @id;
        IF NOT EXISTS (SELECT 1 FROM dbo.route66_runtime_probe WHERE id = @id AND value = 2)
            THROW 51008, 'Runtime round trip failed', 1;
        DELETE FROM dbo.route66_runtime_probe WHERE id = @id;
        IF @@ROWCOUNT <> 1 THROW 51009, 'Runtime delete failed', 1;
        ROLLBACK;
        BEGIN TRY
            BEGIN TRANSACTION;
            EXEC(N'CREATE TABLE dbo.route66_forbidden (id int)');
            ROLLBACK;
            THROW 51010, 'Runtime schema mutation succeeded', 1;
        END TRY
        BEGIN CATCH
            IF @@TRANCOUNT > 0 ROLLBACK;
            IF ERROR_NUMBER() NOT IN (262, 2760) THROW;
        END CATCH;
        """;
}
