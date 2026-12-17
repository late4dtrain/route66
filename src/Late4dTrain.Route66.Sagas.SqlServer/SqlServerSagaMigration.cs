using System;

namespace Late4dTrain.Route66.Sagas.SqlServer;

/// <summary>Offline copy from the legacy table to a separately provisioned exact-key table in the same database.</summary>
public static class SqlServerSagaMigration
{
    /// <summary>Supply one authoritative mapping per source row in this session-local table, including unchanged keys.</summary>
    public const string CreateMappingTable = @"CREATE TABLE #Route66SagaKeys (
    SagaName NVARCHAR(MAX) NOT NULL, OldKey NVARCHAR(MAX) NOT NULL,
    ExpectedVersion BIGINT NOT NULL, NewKey NVARCHAR(MAX) NOT NULL);";

    /// <summary>
    /// Inspect mappings and counts without writing either table. With apply enabled, copy only a complete,
    /// unambiguous mapping. A populated destination must already match the intended copy exactly.
    /// </summary>
    public static string GetScript(SqlServerSagaStoreOptions source, SqlServerSagaStoreOptions destination, bool apply = false)
    {
        if (source is null)
        {
            throw new ArgumentNullException(nameof(source));
        }
        if (destination is null)
        {
            throw new ArgumentNullException(nameof(destination));
        }
        source.ValidateNames(nameof(source));
        destination.ValidateNames(nameof(destination));
        var from = source.QualifiedTableName;
        var to = destination.QualifiedTableName;
        if (source.UseExactKeys || !destination.UseExactKeys || from == to)
        {
            throw new ArgumentException("Supply a legacy source and a separate exact-key destination.");
        }

        // Never infer a timestamp from old text. Check both ends of the map using binary equality and
        // compare the original version again under lock. Values stay in SQL Server, out of command text and logs.
        var inspect = $@"{SqlServerSagaStateStore.SchemaCheck(source)}
{SqlServerSagaStateStore.SchemaCheck(destination)}
IF (SELECT COUNT(*) FROM sys.columns WHERE [object_id] = OBJECT_ID(N'{from.Replace("'", "''")}', N'U')
    AND system_type_id = TYPE_ID(N'nvarchar') AND is_nullable = 0
    AND ((name = N'SagaName' AND max_length = 400) OR (name = N'SagaKey' AND max_length = 500))) <> 2
    THROW 51066, 'Migration requires the standard legacy Route66 saga identity columns.', 1;
DECLARE @Keys TABLE (NameBytes VARBINARY(400) NOT NULL, OldBytes VARBINARY(500) NOT NULL,
                     ExpectedVersion BIGINT NOT NULL, NewBytes VARBINARY(500) NOT NULL);
IF EXISTS (SELECT 1 FROM #Route66SagaKeys
           WHERE DATALENGTH(SagaName) > 400 OR DATALENGTH(OldKey) > 500 OR DATALENGTH(NewKey) > 500)
    THROW 51067, 'A saga name or key exceeds the permitted length.', 1;
INSERT INTO @Keys SELECT CONVERT(VARBINARY(400), SagaName), CONVERT(VARBINARY(500), OldKey),
    ExpectedVersion, CONVERT(VARBINARY(500), NewKey) FROM #Route66SagaKeys;

DECLARE @Source BIGINT, @Active BIGINT, @Target BIGINT, @Mappings BIGINT, @Missing BIGINT, @Ambiguous BIGINT, @Collisions BIGINT;
SELECT @Source = COUNT_BIG(*), @Active = COUNT_BIG([State]) FROM {from} WITH (TABLOCK, HOLDLOCK);
SELECT @Target = COUNT_BIG(*) FROM {to} WITH ({(apply ? "TABLOCKX" : "TABLOCK")}, HOLDLOCK);
SELECT @Mappings = COUNT_BIG(*) FROM @Keys;
SELECT @Missing = COUNT_BIG(*) FROM {from} AS s WHERE NOT EXISTS
    (SELECT 1 FROM @Keys AS m WHERE m.NameBytes = CONVERT(VARBINARY(400), s.SagaName)
      AND m.OldBytes = CONVERT(VARBINARY(500), s.SagaKey) AND m.ExpectedVersion = s.[Version]);
SELECT @Ambiguous = COUNT_BIG(*) FROM
    (SELECT 1 AS flag FROM @Keys GROUP BY NameBytes, OldBytes HAVING COUNT_BIG(*) > 1) AS duplicates;
SELECT @Collisions = COUNT_BIG(*) FROM
    (SELECT 1 AS flag FROM @Keys GROUP BY NameBytes, NewBytes HAVING COUNT_BIG(*) > 1) AS duplicates;
SELECT @Active AS ActiveRows, @Source - @Active AS TerminalRows, @Target AS DestinationRows,
       @Mappings AS Mappings, @Missing AS MissingOrStale, @Ambiguous AS Ambiguous, @Collisions AS Collisions;";
        if (!apply)
        {
            return inspect;
        }

        const string join = @"JOIN @Keys AS m ON m.NameBytes = CONVERT(VARBINARY(400), s.SagaName)
    AND m.OldBytes = CONVERT(VARBINARY(500), s.SagaKey) AND m.ExpectedVersion = s.[Version]";
        const string fields = @"CONVERT(VARBINARY(MAX), [State]), CONVERT(VARBINARY(MAX), UnsentMessages),
        CONVERT(VARBINARY(MAX), HandledMessageIds), [Version], CreatedAt, UpdatedAt";
        return $@"IF @@TRANCOUNT <> 0 OR (2 & @@OPTIONS) <> 0
    THROW 51068, 'Run the offline saga copy in an autocommit session with no active transaction.', 1;
DECLARE @RestoreAbort BIT = CASE WHEN (16384 & @@OPTIONS) = 0 THEN 1 ELSE 0 END;
SET XACT_ABORT ON;
BEGIN TRY
    BEGIN TRANSACTION;
{inspect}
    IF @Missing <> 0 OR @Ambiguous <> 0 OR @Collisions <> 0 OR @Source <> @Mappings
        THROW 51069, 'Every source row requires one current and unique saga key mapping.', 1;
    -- Remember a completed copy even if all terminal rows are subsequently drained.
    DECLARE @Copied BIT = CASE WHEN EXISTS (
        SELECT 1 FROM sys.extended_properties WHERE class = 1 AND minor_id = 0
          AND major_id = OBJECT_ID(N'{to.Replace("'", "''")}', N'U') AND name = N'Route66SagaCopyCompleted')
        THEN 1 ELSE 0 END;
    IF @Target = 0 AND @Copied = 0
        INSERT INTO {to} (SagaNameBytes, SagaKeyBytes, [State], UnsentMessages, HandledMessageIds, [Version], CreatedAt, UpdatedAt)
        SELECT m.NameBytes, m.NewBytes, s.[State], s.UnsentMessages, s.HandledMessageIds, s.[Version], s.CreatedAt, s.UpdatedAt
        FROM {from} AS s {join};
    IF @Source <> (SELECT COUNT_BIG(*) FROM {to}) OR EXISTS (
        SELECT m.NameBytes, m.NewBytes, {fields} FROM {from} AS s {join}
        EXCEPT
        SELECT SagaNameBytes, SagaKeyBytes, {fields} FROM {to})
        THROW 51070, 'The destination differs from the intended migration. No rows were copied.', 1;
    IF @Copied = 0
        EXEC sys.sp_addextendedproperty @name=N'Route66SagaCopyCompleted', @value=1,
             @level0type=N'SCHEMA', @level0name=N'{destination.Schema.Replace("'", "''")}',
             @level1type=N'TABLE', @level1name=N'{destination.TableName.Replace("'", "''")}';
    COMMIT TRANSACTION;
    IF @RestoreAbort = 1 SET XACT_ABORT OFF;
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
    IF @RestoreAbort = 1 SET XACT_ABORT OFF;
    THROW;
END CATCH;";
    }
}
