namespace DealerPlatform.Data.Sql;

/// <summary>
/// The SQL that both rollout step (d) migrations of people data encryption share (<c>PeoplePlaintextRemoved</c> in this project,
/// <c>IdentityInvitePlaintextRemoved</c> in the account store's), Task 8 review m3 to m5. Fixed text: the PRINT lines are matched exactly by
/// the migrator's allow-list (<c>DatabaseMigrator.ScriptCounts</c>).
/// </summary>
public static class PeopleStepDSql
{
    /// <summary>
    /// The batch that rebuilds <paramref name="table"/>: online where the engine allows it (EngineEdition 3: Enterprise, Developer and
    /// Evaluation; 5: Azure SQL Database; 8: Azure SQL Managed Instance), waiting at low priority for at most a minute and then giving up
    /// itself rather than blocking the application; offline elsewhere. One PRINT line says which (fixed text, shown by the migrator).
    /// </summary>
    public static string Rebuild(string table, string shown) => $$"""
        IF CAST(SERVERPROPERTY('EngineEdition') AS int) IN (3, 5, 8)
        BEGIN
            EXEC (N'ALTER TABLE {{table}} REBUILD WITH (ONLINE = ON (WAIT_AT_LOW_PRIORITY (MAX_DURATION = 1 MINUTES, ABORT_AFTER_WAIT = SELF)));');
            PRINT N'People data encryption step (d): {{shown}} rebuilt online.';
        END
        ELSE
        BEGIN
            EXEC (N'ALTER TABLE {{table}} REBUILD;');
            PRINT N'People data encryption step (d): {{shown}} rebuilt offline (this edition has no online rebuild).';
        END
        """;

    /// <summary>How long one attempt of a step (d) drop waits for its lock, how many attempts are made, and the pause between them.</summary>
    public const int DropLockTimeoutMilliseconds = 3000, DropAttempts = 5;

    public const string DropPause = "00:00:05";

    /// <summary>
    /// <paramref name="drop"/> in a transaction of its own per attempt, with a short lock timeout (error 1222), tried again after a pause up
    /// to <see cref="DropAttempts"/> times; any other error, or the last timeout, is raised (the migrator then exits 6).
    /// </summary>
    public static string DropWithRetries(string drop) => $$"""
        DECLARE @Attempt int = 1;
        WHILE 1 = 1
        BEGIN
            BEGIN TRY
                SET LOCK_TIMEOUT {{DropLockTimeoutMilliseconds}};
                BEGIN TRANSACTION;
        {{drop}}
                COMMIT TRANSACTION;
                SET LOCK_TIMEOUT -1;
                BREAK;
            END TRY
            BEGIN CATCH
                IF @@TRANCOUNT > 0
                    ROLLBACK TRANSACTION;
                SET LOCK_TIMEOUT -1;
                IF ERROR_NUMBER() <> 1222 OR @Attempt >= {{DropAttempts}}
                    THROW;
                SET @Attempt += 1;
                WAITFOR DELAY '{{DropPause}}';
            END CATCH;
        END;
        """;

    /// <summary>Task 8 review m5: change-log rows outside every dealership platform.Tenant lists (read only; prints one count).</summary>
    public const string OutsideEveryDealership = """
        DECLARE @XactAbortWasOn bit = IIF(@@OPTIONS & 16384 = 16384, 1, 0);
        SET XACT_ABORT ON;
        DECLARE @Tenants TABLE (Id uniqueidentifier NOT NULL PRIMARY KEY);
        BEGIN TRANSACTION;
        CREATE USER [dp_migration_audit_outside] WITHOUT LOGIN;
        ALTER ROLE dp_platform ADD MEMBER [dp_migration_audit_outside];
        EXECUTE AS USER = N'dp_migration_audit_outside';
        INSERT @Tenants (Id) SELECT Id FROM platform.Tenant;
        REVERT;
        ALTER ROLE dp_platform DROP MEMBER [dp_migration_audit_outside];
        DROP USER [dp_migration_audit_outside];
        COMMIT TRANSACTION;
        IF @XactAbortWasOn = 0
            SET XACT_ABORT OFF;

        DECLARE @Visible bigint = 0, @Count bigint, @TenantId uniqueidentifier;
        BEGIN TRY
            DECLARE tenants CURSOR LOCAL FAST_FORWARD FOR SELECT Id FROM @Tenants ORDER BY Id;
            OPEN tenants;
            FETCH NEXT FROM tenants INTO @TenantId;
            WHILE @@FETCH_STATUS = 0
            BEGIN
                EXEC sys.sp_set_session_context @key = N'TenantId', @value = @TenantId;
                SELECT @Count = COUNT_BIG(*) FROM platform.AuditLog WHERE TenantId = @TenantId;
                SET @Visible += @Count;
                FETCH NEXT FROM tenants INTO @TenantId;
            END;
            CLOSE tenants;
            DEALLOCATE tenants;
            EXEC sys.sp_set_session_context @key = N'TenantId', @value = NULL;
        END TRY
        BEGIN CATCH
            EXEC sys.sp_set_session_context @key = N'TenantId', @value = NULL;
            THROW;
        END CATCH;

        DECLARE @Total bigint = (SELECT ISNULL(SUM(row_count), 0) FROM sys.dm_db_partition_stats
                                 WHERE object_id = OBJECT_ID(N'platform.AuditLog') AND index_id IN (0, 1));
        DECLARE @Outside int = CAST(IIF(@Total > @Visible, @Total - @Visible, 0) AS int);
        PRINT FORMATMESSAGE(N'People audit rewrite: %d change-log row(s) belong to no dealership in platform.Tenant and were not checked.', @Outside);
        """;
}
