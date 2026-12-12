-- Brings the per-schema tenant policies (security.TenantPolicy_{schema}) in line with the tables that exist.
-- Diff-based: only predicates that are missing or wrong are touched, so a second run issues no DDL.
-- Atomic: one transaction; any failure rolls back every change (TRY/CATCH also catches compile errors raised
-- inside the dynamic DDL, which XACT_ABORT alone would not).
CREATE OR ALTER PROCEDURE security.usp_RebuildTenantPolicies
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @msg nvarchar(2048), @lock int, @i int = 1, @n int, @sql nvarchar(max);

    DECLARE @Schemas TABLE (SchemaName sysname COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY);
    INSERT @Schemas (SchemaName) VALUES
        (N'platform'), (N'crm'), (N'inventory'), (N'sales'), (N'fi'), (N'service'),
        (N'parts'), (N'accounting'), (N'web'), (N'integration'), (N'conversion'), (N'chat');

    DECLARE @Tables TABLE (
        ObjectId     int NOT NULL PRIMARY KEY,
        SchemaName   sysname COLLATE DATABASE_DEFAULT NOT NULL,
        TableName    sysname COLLATE DATABASE_DEFAULT NOT NULL,
        TemporalType tinyint NOT NULL,
        KeyColumn    sysname COLLATE DATABASE_DEFAULT NOT NULL);

    DECLARE @Desired TABLE (
        PolicyName    sysname COLLATE DATABASE_DEFAULT NOT NULL,
        ObjectId      int NOT NULL,
        TargetName    nvarchar(300) COLLATE DATABASE_DEFAULT NOT NULL,
        PredicateType tinyint NOT NULL,
        Operation     tinyint NULL,
        FunctionName  sysname COLLATE DATABASE_DEFAULT NOT NULL,
        KeyColumn     sysname COLLATE DATABASE_DEFAULT NOT NULL,
        Definition    nvarchar(400) COLLATE DATABASE_DEFAULT NOT NULL);

    DECLARE @Current TABLE (
        PolicyName    sysname COLLATE DATABASE_DEFAULT NOT NULL,
        ObjectId      int NOT NULL,
        TargetName    nvarchar(300) COLLATE DATABASE_DEFAULT NOT NULL,
        PredicateType tinyint NOT NULL,
        Operation     tinyint NULL,
        Definition    nvarchar(max) COLLATE DATABASE_DEFAULT NOT NULL);

    DECLARE @Policies TABLE (
        PolicyName    sysname COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY,
        PolicyExists  bit NOT NULL,
        IsEnabled     bit NULL,
        IsSchemaBound bit NULL,
        DesiredCount  int NOT NULL);

    DECLARE @Stmts TABLE (Seq int IDENTITY(1, 1) PRIMARY KEY, Sql nvarchar(max) NOT NULL);

    BEGIN TRY
        BEGIN TRANSACTION;

        EXEC @lock = sys.sp_getapplock @Resource = N'security.TenantPolicies', @LockMode = N'Exclusive',
                                       @LockOwner = N'Transaction', @LockTimeout = 60000;
        IF @lock < 0
            THROW 50010, N'usp_RebuildTenantPolicies: could not acquire the tenant policy lock.', 1;

        -- Tables that must be covered: every user table with a TenantId column, plus platform.Tenant (on Id),
        -- minus the routing tables in security.RlsExclusion.
        INSERT @Tables (ObjectId, SchemaName, TableName, TemporalType, KeyColumn)
        SELECT t.object_id, s.name, t.name, t.temporal_type,
               CASE WHEN s.name = N'platform' AND t.name = N'Tenant' THEN N'Id' ELSE N'TenantId' END
        FROM sys.tables t
        JOIN sys.schemas s ON s.schema_id = t.schema_id
        WHERE t.is_ms_shipped = 0
          AND (EXISTS (SELECT 1 FROM sys.columns c WHERE c.object_id = t.object_id AND c.name = N'TenantId')
               OR (s.name = N'platform' AND t.name = N'Tenant'))
          AND NOT EXISTS (SELECT 1 FROM security.RlsExclusion e WHERE e.SchemaName = s.name AND e.TableName = t.name);

        -- Fail closed: a tenant table outside the known schemas would otherwise be silently uncovered.
        SET @msg = (SELECT STRING_AGG(CAST(QUOTENAME(SchemaName) + N'.' + QUOTENAME(TableName) AS nvarchar(max)), N', ')
                    FROM @Tables WHERE SchemaName NOT IN (SELECT SchemaName FROM @Schemas));
        IF @msg IS NOT NULL
        BEGIN
            SET @msg = LEFT(N'usp_RebuildTenantPolicies: tables with a TenantId column outside the tenant schemas: '
                            + @msg + N'. Move them into a tenant schema or add them to security.RlsExclusion.', 2048);
            THROW 50011, @msg, 1;
        END;

        -- Desired predicates. Operation: 1 AFTER INSERT, 2 AFTER UPDATE, 4 BEFORE DELETE (NULL for FILTER).
        -- Temporal history tables (temporal_type = 1) take a FILTER only: BLOCK predicates aren't allowed there.
        INSERT @Desired (PolicyName, ObjectId, TargetName, PredicateType, Operation, FunctionName, KeyColumn, Definition)
        SELECT N'TenantPolicy_' + t.SchemaName, t.ObjectId, QUOTENAME(t.SchemaName) + N'.' + QUOTENAME(t.TableName),
               k.PredicateType, k.Operation, f.FunctionName, t.KeyColumn,
               N'([security].[' + f.FunctionName + N']([' + t.KeyColumn + N']))'
        FROM @Tables t
        CROSS JOIN (VALUES (CAST(0 AS tinyint), CAST(NULL AS tinyint)),
                           (CAST(1 AS tinyint), CAST(1 AS tinyint)),
                           (CAST(1 AS tinyint), CAST(2 AS tinyint)),
                           (CAST(1 AS tinyint), CAST(4 AS tinyint))) k (PredicateType, Operation)
        CROSS APPLY (SELECT CASE
            WHEN t.SchemaName = N'platform' AND t.TableName = N'Tenant' AND k.PredicateType = 0
                THEN N'fn_TenantOrPlatformPredicate'
            WHEN t.SchemaName = N'platform' AND t.TableName IN (N'OutboxMessage', N'InboxMessage')
                THEN N'fn_TenantOrRelayPredicate'
            ELSE N'fn_TenantPredicate' END) f (FunctionName)
        WHERE t.TemporalType <> 1 OR k.PredicateType = 0;

        INSERT @Current (PolicyName, ObjectId, TargetName, PredicateType, Operation, Definition)
        SELECT pol.name, p.target_object_id,
               QUOTENAME(OBJECT_SCHEMA_NAME(p.target_object_id)) + N'.' + QUOTENAME(OBJECT_NAME(p.target_object_id)),
               p.predicate_type, p.operation, p.predicate_definition
        FROM sys.security_predicates p
        JOIN sys.security_policies pol ON pol.object_id = p.object_id
        WHERE pol.schema_id = SCHEMA_ID(N'security')
          AND pol.name IN (SELECT N'TenantPolicy_' + SchemaName FROM @Schemas);

        INSERT @Policies (PolicyName, PolicyExists, IsEnabled, IsSchemaBound, DesiredCount)
        SELECT N'TenantPolicy_' + s.SchemaName, IIF(pol.object_id IS NULL, 0, 1), pol.is_enabled, pol.is_schema_bound,
               (SELECT COUNT(*) FROM @Desired d WHERE d.PolicyName = N'TenantPolicy_' + s.SchemaName)
        FROM @Schemas s
        LEFT JOIN sys.security_policies pol
               ON pol.schema_id = SCHEMA_ID(N'security') AND pol.name = N'TenantPolicy_' + s.SchemaName;

        -- A policy with nothing left to cover is dropped (and created lazily when its schema gets a tenant table);
        -- a policy that isn't schema-bound is dropped and recreated, since SCHEMABINDING can't be altered.
        INSERT @Stmts (Sql)
        SELECT N'DROP SECURITY POLICY security.' + QUOTENAME(PolicyName) + N';'
        FROM @Policies
        WHERE PolicyExists = 1 AND (DesiredCount = 0 OR IsSchemaBound = 0)
        ORDER BY PolicyName;

        DELETE c FROM @Current c JOIN @Policies p ON p.PolicyName = c.PolicyName
        WHERE p.PolicyExists = 1 AND (p.DesiredCount = 0 OR p.IsSchemaBound = 0);
        UPDATE @Policies SET PolicyExists = 0 WHERE PolicyExists = 1 AND (DesiredCount = 0 OR IsSchemaBound = 0);

        -- Drop predicates that exist but aren't desired exactly (wrong function/column, or table no longer covered).
        INSERT @Stmts (Sql)
        SELECT N'ALTER SECURITY POLICY security.' + QUOTENAME(c.PolicyName) + N' '
               + STRING_AGG(CAST(N'DROP ' + IIF(c.PredicateType = 0, N'FILTER', N'BLOCK') + N' PREDICATE ON ' + c.TargetName
                                 + ISNULL(N' ' + op.Text, N'') AS nvarchar(max)), N', ')
                   WITHIN GROUP (ORDER BY c.PredicateType, c.Operation)
               + N';'
        FROM @Current c
        CROSS APPLY (SELECT CASE c.Operation WHEN 1 THEN N'AFTER INSERT' WHEN 2 THEN N'AFTER UPDATE'
                                             WHEN 3 THEN N'BEFORE UPDATE' WHEN 4 THEN N'BEFORE DELETE' END) op (Text)
        WHERE NOT EXISTS (SELECT 1 FROM @Desired d
                          WHERE d.PolicyName = c.PolicyName AND d.ObjectId = c.ObjectId
                            AND d.PredicateType = c.PredicateType AND ISNULL(d.Operation, 0) = ISNULL(c.Operation, 0)
                            AND d.Definition = c.Definition)
        GROUP BY c.PolicyName, c.TargetName
        ORDER BY c.PolicyName, c.TargetName;

        -- Missing policies are created with all their predicates in one statement.
        INSERT @Stmts (Sql)
        SELECT N'CREATE SECURITY POLICY security.' + QUOTENAME(p.PolicyName) + N' '
               + STRING_AGG(CAST(a.Clause AS nvarchar(max)), N', ') WITHIN GROUP (ORDER BY a.TargetName, a.PredicateType, a.Operation)
               + N' WITH (STATE = ON, SCHEMABINDING = ON);'
        FROM @Policies p
        CROSS APPLY (
            SELECT d.TargetName, d.PredicateType, d.Operation,
                   N'ADD ' + IIF(d.PredicateType = 0, N'FILTER', N'BLOCK') + N' PREDICATE security.' + QUOTENAME(d.FunctionName)
                   + N'(' + QUOTENAME(d.KeyColumn) + N') ON ' + d.TargetName
                   + CASE d.Operation WHEN 1 THEN N' AFTER INSERT' WHEN 2 THEN N' AFTER UPDATE' WHEN 4 THEN N' BEFORE DELETE' ELSE N'' END
                   AS Clause
            FROM @Desired d WHERE d.PolicyName = p.PolicyName) a
        WHERE p.PolicyExists = 0 AND p.DesiredCount > 0
        GROUP BY p.PolicyName
        ORDER BY p.PolicyName;

        -- Existing policies get only the predicates they lack, one ALTER per table.
        INSERT @Stmts (Sql)
        SELECT N'ALTER SECURITY POLICY security.' + QUOTENAME(d.PolicyName) + N' '
               + STRING_AGG(CAST(N'ADD ' + IIF(d.PredicateType = 0, N'FILTER', N'BLOCK') + N' PREDICATE security.'
                                 + QUOTENAME(d.FunctionName) + N'(' + QUOTENAME(d.KeyColumn) + N') ON ' + d.TargetName
                                 + CASE d.Operation WHEN 1 THEN N' AFTER INSERT' WHEN 2 THEN N' AFTER UPDATE'
                                                    WHEN 4 THEN N' BEFORE DELETE' ELSE N'' END AS nvarchar(max)), N', ')
                   WITHIN GROUP (ORDER BY d.PredicateType, d.Operation)
               + N';'
        FROM @Desired d
        JOIN @Policies p ON p.PolicyName = d.PolicyName AND p.PolicyExists = 1
        WHERE NOT EXISTS (SELECT 1 FROM @Current c
                          WHERE c.PolicyName = d.PolicyName AND c.ObjectId = d.ObjectId
                            AND c.PredicateType = d.PredicateType AND ISNULL(c.Operation, 0) = ISNULL(d.Operation, 0)
                            AND c.Definition = d.Definition)
        GROUP BY d.PolicyName, d.TargetName
        ORDER BY d.PolicyName, d.TargetName;

        -- A policy someone switched off is switched back on.
        INSERT @Stmts (Sql)
        SELECT N'ALTER SECURITY POLICY security.' + QUOTENAME(PolicyName) + N' WITH (STATE = ON);'
        FROM @Policies
        WHERE PolicyExists = 1 AND IsEnabled = 0
        ORDER BY PolicyName;

        SET @n = (SELECT COUNT(*) FROM @Stmts);
        WHILE @i <= @n
        BEGIN
            SELECT @sql = Sql FROM @Stmts WHERE Seq = @i;
            EXEC sys.sp_executesql @sql;
            SET @i += 1;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END
GO
-- Drops every security predicate on one table, so it can be dropped or altered under schema-bound policies.
-- A policy left without predicates is dropped; usp_RebuildTenantPolicies recreates it when needed.
CREATE OR ALTER PROCEDURE security.usp_RemoveTableFromPolicies
    @Schema sysname,
    @Table  sysname
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @ObjectId int = OBJECT_ID(QUOTENAME(@Schema) + N'.' + QUOTENAME(@Table), N'U');
    IF @ObjectId IS NULL
        RETURN;

    DECLARE @lock int, @i int = 1, @n int, @sql nvarchar(max);
    DECLARE @Stmts TABLE (Seq int IDENTITY(1, 1) PRIMARY KEY, Sql nvarchar(max) NOT NULL);
    DECLARE @Affected TABLE (PolicyId int NOT NULL PRIMARY KEY, PolicyName nvarchar(300) NOT NULL);

    BEGIN TRY
        BEGIN TRANSACTION;

        EXEC @lock = sys.sp_getapplock @Resource = N'security.TenantPolicies', @LockMode = N'Exclusive',
                                       @LockOwner = N'Transaction', @LockTimeout = 60000;
        IF @lock < 0
            THROW 50010, N'usp_RemoveTableFromPolicies: could not acquire the tenant policy lock.', 1;

        INSERT @Affected (PolicyId, PolicyName)
        SELECT DISTINCT pol.object_id, QUOTENAME(SCHEMA_NAME(pol.schema_id)) + N'.' + QUOTENAME(pol.name)
        FROM sys.security_predicates p
        JOIN sys.security_policies pol ON pol.object_id = p.object_id
        WHERE p.target_object_id = @ObjectId;

        INSERT @Stmts (Sql)
        SELECT N'ALTER SECURITY POLICY ' + a.PolicyName + N' '
               + STRING_AGG(CAST(N'DROP ' + IIF(p.predicate_type = 0, N'FILTER', N'BLOCK') + N' PREDICATE ON '
                                 + QUOTENAME(@Schema) + N'.' + QUOTENAME(@Table)
                                 + CASE p.operation WHEN 1 THEN N' AFTER INSERT' WHEN 2 THEN N' AFTER UPDATE'
                                                    WHEN 3 THEN N' BEFORE UPDATE' WHEN 4 THEN N' BEFORE DELETE' ELSE N'' END
                                 AS nvarchar(max)), N', ')
               + N';'
        FROM @Affected a
        JOIN sys.security_predicates p ON p.object_id = a.PolicyId AND p.target_object_id = @ObjectId
        GROUP BY a.PolicyName
        ORDER BY a.PolicyName;

        SET @n = (SELECT COUNT(*) FROM @Stmts);
        WHILE @i <= @n
        BEGIN
            SELECT @sql = Sql FROM @Stmts WHERE Seq = @i;
            EXEC sys.sp_executesql @sql;
            SET @i += 1;
        END;

        -- Drop policies that are now empty.
        DELETE @Stmts;
        INSERT @Stmts (Sql)
        SELECT N'DROP SECURITY POLICY ' + a.PolicyName + N';'
        FROM @Affected a
        WHERE NOT EXISTS (SELECT 1 FROM sys.security_predicates p WHERE p.object_id = a.PolicyId)
        ORDER BY a.PolicyName;

        SELECT @i = MIN(Seq), @n = MAX(Seq) FROM @Stmts;
        WHILE @i <= @n
        BEGIN
            SELECT @sql = Sql FROM @Stmts WHERE Seq = @i;
            EXEC sys.sp_executesql @sql;
            SET @i += 1;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END
