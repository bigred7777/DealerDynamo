-- Makes dp_app's permissions match the manifests exactly: revoke everything dp_app holds, then grant what
-- security.TableAccess and security.ProcAccess say, then apply security.ColumnDeny. One transaction, so no
-- session ever observes the gap between revoke and grant, and a failure leaves the previous grants in place.
-- Errors: 50020-50029 (manifest and role hygiene checks below), 50073 (dp_scheduler holds more than its procedures; Plan 3 Task 2),
-- 50074 (dp_killswitch holds more than UPDATE of an entitlement's end; Plan 4 Task 8).
CREATE OR ALTER PROCEDURE security.usp_ApplyGrants
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @msg nvarchar(2048), @lock int, @i int = 1, @n int, @sql nvarchar(max);
    DECLARE @Stmts TABLE (Seq int IDENTITY(1, 1) PRIMARY KEY, Sql nvarchar(max) NOT NULL);

    IF DATABASE_PRINCIPAL_ID(N'dp_app') IS NULL
        THROW 50020, N'usp_ApplyGrants: role dp_app does not exist.', 1;

    -- Every user table needs a row (fail closed: an unlisted table must not silently keep stale grants). Except
    -- AccountsDbContext's migrations history: EF creates it before the first Accounts migration inserts its row, and it
    -- outlives an Accounts migrate-down to 0 (its row goes with the migration; dp_app is revoked everywhere first anyway).
    SET @msg = (SELECT STRING_AGG(CAST(QUOTENAME(s.name) + N'.' + QUOTENAME(t.name) AS nvarchar(max)), N', ')
                FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
                WHERE t.is_ms_shipped = 0
                  AND NOT (s.name = N'identity' AND t.name = N'__AccountsMigrationsHistory')
                  AND NOT EXISTS (SELECT 1 FROM security.TableAccess a WHERE a.SchemaName = s.name AND a.TableName = t.name));
    IF @msg IS NOT NULL
    BEGIN
        SET @msg = LEFT(N'usp_ApplyGrants: tables without a security.TableAccess row: ' + @msg, 2048);
        THROW 50021, @msg, 1;
    END;

    SET @msg = (SELECT STRING_AGG(CAST(QUOTENAME(SchemaName) + N'.' + QUOTENAME(TableName) AS nvarchar(max)), N', ')
                FROM security.TableAccess
                WHERE OBJECT_ID(QUOTENAME(SchemaName) + N'.' + QUOTENAME(TableName), N'U') IS NULL);
    IF @msg IS NOT NULL
    BEGIN
        SET @msg = LEFT(N'usp_ApplyGrants: security.TableAccess rows for tables that do not exist: ' + @msg, 2048);
        THROW 50022, @msg, 1;
    END;

    SET @msg = (SELECT STRING_AGG(CAST(QUOTENAME(SchemaName) + N'.' + QUOTENAME(ProcName) AS nvarchar(max)), N', ')
                FROM security.ProcAccess
                WHERE OBJECT_ID(QUOTENAME(SchemaName) + N'.' + QUOTENAME(ProcName), N'P') IS NULL);
    IF @msg IS NOT NULL
    BEGIN
        SET @msg = LEFT(N'usp_ApplyGrants: security.ProcAccess rows for procedures that do not exist: ' + @msg, 2048);
        THROW 50023, @msg, 1;
    END;

    SET @msg = (SELECT STRING_AGG(CAST(QUOTENAME(SchemaName) + N'.' + QUOTENAME(TableName) + N'.' + QUOTENAME(ColumnName) AS nvarchar(max)), N', ')
                FROM security.ColumnDeny
                WHERE COLUMNPROPERTY(OBJECT_ID(QUOTENAME(SchemaName) + N'.' + QUOTENAME(TableName), N'U'), ColumnName, 'ColumnId') IS NULL);
    IF @msg IS NOT NULL
    BEGIN
        SET @msg = LEFT(N'usp_ApplyGrants: security.ColumnDeny rows for columns that do not exist: ' + @msg, 2048);
        THROW 50024, @msg, 1;
    END;

    -- Routing tables are outside RLS, so dp_app may reach them only through procedures.
    SET @msg = (SELECT STRING_AGG(CAST(QUOTENAME(e.SchemaName) + N'.' + QUOTENAME(e.TableName) AS nvarchar(max)), N', ')
                FROM security.RlsExclusion e
                JOIN security.TableAccess a ON a.SchemaName = e.SchemaName AND a.TableName = e.TableName
                WHERE a.AppAccess <> N'ProcOnly');
    IF @msg IS NOT NULL
    BEGIN
        SET @msg = LEFT(N'usp_ApplyGrants: tables excluded from RLS must be ProcOnly: ' + @msg, 2048);
        THROW 50025, @msg, 1;
    END;

    -- Role hygiene: the runtime roles hold exactly what the manifests give them. A role they were added to
    -- (db_datareader, db_owner, ...) or a schema they own would carry permissions this procedure never revokes.
    -- The intended topology: dp_platform and dp_killswitch (Plan 4 Task 8) are members of dp_app, and nothing else is a member of any
    -- role. dp_identity (the account store, schema identity only) and dp_scheduler (the job claimer) are held to the same rule.
    SET @msg = (SELECT STRING_AGG(CAST(m.name COLLATE DATABASE_DEFAULT + N' in ' + r.name COLLATE DATABASE_DEFAULT AS nvarchar(max)), N', ')
                FROM sys.database_role_members rm
                JOIN sys.database_principals m ON m.principal_id = rm.member_principal_id
                JOIN sys.database_principals r ON r.principal_id = rm.role_principal_id
                WHERE m.name IN (N'dp_app', N'dp_relay', N'dp_platform', N'dp_identity', N'dp_scheduler', N'dp_killswitch')
                  AND NOT (m.name IN (N'dp_platform', N'dp_killswitch') AND r.name = N'dp_app'));
    IF @msg IS NOT NULL
    BEGIN
        SET @msg = LEFT(N'usp_ApplyGrants: runtime roles are members of unintended roles: ' + @msg, 2048);
        THROW 50027, @msg, 1;
    END;

    SET @msg = (SELECT STRING_AGG(CAST(QUOTENAME(s.name) + N' (owner ' + o.name COLLATE DATABASE_DEFAULT + N')' AS nvarchar(max)), N', ')
                FROM sys.schemas s
                JOIN sys.database_principals o ON o.principal_id = s.principal_id
                WHERE o.name IN (N'dp_app', N'dp_relay', N'dp_platform', N'dp_identity', N'dp_scheduler', N'dp_killswitch'));
    IF @msg IS NOT NULL
    BEGIN
        SET @msg = LEFT(N'usp_ApplyGrants: runtime roles own schemas: ' + @msg, 2048);
        THROW 50028, @msg, 1;
    END;

    -- dp_scheduler (frozen 007, Repeatable/121) holds EXECUTE on the four job-claim procedures (claim, complete, fail, release) and
    -- nothing else: it claims every
    -- tenant's jobs, so any further permission (a table, a schema, a DENY that masks a grant elsewhere) is refused.
    SET @msg = (SELECT STRING_AGG(CAST(p.state_desc COLLATE DATABASE_DEFAULT + N' ' + p.permission_name COLLATE DATABASE_DEFAULT + N' '
                                       + CASE p.class WHEN 1 THEN QUOTENAME(OBJECT_SCHEMA_NAME(p.major_id)) + N'.' + QUOTENAME(OBJECT_NAME(p.major_id))
                                                      ELSE p.class_desc COLLATE DATABASE_DEFAULT END AS nvarchar(max)), N', ')
                FROM sys.database_permissions p
                WHERE p.grantee_principal_id = DATABASE_PRINCIPAL_ID(N'dp_scheduler')
                  AND NOT (p.class = 1 AND p.minor_id = 0 AND p.state = N'G' AND p.permission_name = N'EXECUTE'
                           AND p.major_id IN (OBJECT_ID(N'platform.usp_ClaimDueJobs', N'P'), OBJECT_ID(N'platform.usp_CompleteJob', N'P'),
                                              OBJECT_ID(N'platform.usp_FailJob', N'P'), OBJECT_ID(N'platform.usp_ReleaseJob', N'P'))));
    IF @msg IS NOT NULL
    BEGIN
        SET @msg = LEFT(N'usp_ApplyGrants: dp_scheduler holds permissions beyond the job-claim procedures: ' + @msg, 2048);
        THROW 50073, @msg, 1;
    END;

    -- dp_killswitch (Plan 4 Task 8, migration CrmConsentCapturedBy): the third-party consent kill switch's login. Beyond its dp_app
    -- membership it holds UPDATE of platform.TenantEntitlement's EffectiveTo, UpdatedAt and UpdatedBy (what EntitlementService.EndAsync
    -- writes) and nothing else: no INSERT (it never grants), no other column, no other object.
    SET @msg = (SELECT STRING_AGG(CAST(p.state_desc COLLATE DATABASE_DEFAULT + N' ' + p.permission_name COLLATE DATABASE_DEFAULT + N' '
                                       + CASE p.class WHEN 1 THEN QUOTENAME(OBJECT_SCHEMA_NAME(p.major_id)) + N'.' + QUOTENAME(OBJECT_NAME(p.major_id))
                                                                  + ISNULL(N' (' + COL_NAME(p.major_id, p.minor_id) + N')', N'')
                                                      ELSE p.class_desc COLLATE DATABASE_DEFAULT END AS nvarchar(max)), N', ')
                FROM sys.database_permissions p
                WHERE p.grantee_principal_id = DATABASE_PRINCIPAL_ID(N'dp_killswitch')
                  AND NOT (p.class = 1 AND p.minor_id <> 0 AND p.state = N'G' AND p.permission_name = N'UPDATE'
                           AND p.major_id = OBJECT_ID(N'platform.TenantEntitlement', N'U')
                           AND COL_NAME(p.major_id, p.minor_id) IN (N'EffectiveTo', N'UpdatedAt', N'UpdatedBy')));
    IF @msg IS NOT NULL
    BEGIN
        SET @msg = LEFT(N'usp_ApplyGrants: dp_killswitch holds permissions beyond UPDATE of an entitlement''s end: ' + @msg, 2048);
        THROW 50074, @msg, 1;
    END;

    -- public reaches every user, so it may hold nothing on user objects, schemas or types. What SQL Server itself
    -- grants public lives on ms-shipped objects and in sys / INFORMATION_SCHEMA, which are excluded.
    SET @msg = (SELECT STRING_AGG(CAST(x.Item + N' ' + x.Permission AS nvarchar(max)), N', ')
                FROM (SELECT QUOTENAME(OBJECT_SCHEMA_NAME(p.major_id)) + N'.' + QUOTENAME(OBJECT_NAME(p.major_id)) COLLATE DATABASE_DEFAULT AS Item, p.permission_name COLLATE DATABASE_DEFAULT AS Permission
                      FROM sys.database_permissions p
                      JOIN sys.objects ob ON ob.object_id = p.major_id
                      WHERE p.grantee_principal_id = DATABASE_PRINCIPAL_ID(N'public') AND p.class = 1
                        AND p.state IN (N'G', N'W') AND ob.is_ms_shipped = 0
                        AND SCHEMA_NAME(ob.schema_id) NOT IN (N'sys', N'INFORMATION_SCHEMA')
                      UNION ALL
                      SELECT N'schema ' + QUOTENAME(SCHEMA_NAME(p.major_id)), p.permission_name COLLATE DATABASE_DEFAULT
                      FROM sys.database_permissions p
                      WHERE p.grantee_principal_id = DATABASE_PRINCIPAL_ID(N'public') AND p.class = 3
                        AND p.state IN (N'G', N'W') AND SCHEMA_NAME(p.major_id) NOT IN (N'sys', N'INFORMATION_SCHEMA')
                      UNION ALL
                      SELECT N'type ' + QUOTENAME(SCHEMA_NAME(ty.schema_id)) + N'.' + QUOTENAME(ty.name), p.permission_name COLLATE DATABASE_DEFAULT
                      FROM sys.database_permissions p
                      JOIN sys.types ty ON ty.user_type_id = p.major_id
                      WHERE p.grantee_principal_id = DATABASE_PRINCIPAL_ID(N'public') AND p.class = 6
                        AND p.state IN (N'G', N'W') AND ty.is_user_defined = 1) x);
    IF @msg IS NOT NULL
    BEGIN
        SET @msg = LEFT(N'usp_ApplyGrants: public holds permissions on user objects: ' + @msg, 2048);
        THROW 50029, @msg, 1;
    END;

    BEGIN TRY
        BEGIN TRANSACTION;

        EXEC @lock = sys.sp_getapplock @Resource = N'security.ApplyGrants', @LockMode = N'Exclusive',
                                       @LockOwner = N'Transaction', @LockTimeout = 60000;
        IF @lock < 0
            THROW 50026, N'usp_ApplyGrants: could not acquire the grants lock.', 1;

        -- 1. Revoke every permission dp_app holds: database (0), object/column (1), schema (3), type (6).
        INSERT @Stmts (Sql)
        SELECT N'REVOKE ' + p.permission_name
               + CASE p.class
                     WHEN 0 THEN N''
                     WHEN 1 THEN N' ON OBJECT::' + QUOTENAME(OBJECT_SCHEMA_NAME(p.major_id)) + N'.' + QUOTENAME(OBJECT_NAME(p.major_id))
                                 + IIF(p.minor_id > 0, N'(' + QUOTENAME(COL_NAME(p.major_id, p.minor_id)) + N')', N'')
                     WHEN 3 THEN N' ON SCHEMA::' + QUOTENAME(SCHEMA_NAME(p.major_id))
                     WHEN 6 THEN N' ON TYPE::' + QUOTENAME(SCHEMA_NAME(ty.schema_id)) + N'.' + QUOTENAME(ty.name)
                 END
               + N' FROM dp_app CASCADE;'
        FROM sys.database_permissions p
        LEFT JOIN sys.types ty ON p.class = 6 AND ty.user_type_id = p.major_id
        WHERE p.grantee_principal_id = DATABASE_PRINCIPAL_ID(N'dp_app')
          AND p.class IN (0, 1, 3, 6)
        ORDER BY p.class, p.major_id, p.minor_id, p.permission_name;

        -- 2. Table grants from the manifest; ProcOnly tables are explicitly denied, ReadProcWrite tables are readable
        --    with writes explicitly denied (procedures still write them through ownership chaining).
        INSERT @Stmts (Sql)
        SELECT N'DENY INSERT, UPDATE, DELETE ON OBJECT::' + QUOTENAME(a.SchemaName) + N'.' + QUOTENAME(a.TableName) + N' TO dp_app;'
        FROM security.TableAccess a
        WHERE a.AppAccess = N'ReadProcWrite'
        ORDER BY a.SchemaName, a.TableName;

        INSERT @Stmts (Sql)
        SELECT CASE a.AppAccess
                   WHEN N'ProcOnly' THEN N'DENY SELECT, INSERT, UPDATE, DELETE'
                   ELSE N'GRANT ' + CASE a.AppAccess
                                        WHEN N'ReadWriteDelete' THEN N'SELECT, INSERT, UPDATE, DELETE'
                                        WHEN N'ReadWrite'       THEN N'SELECT, INSERT, UPDATE'
                                        WHEN N'ReadInsert'      THEN N'SELECT, INSERT'
                                        WHEN N'ReadOnly'        THEN N'SELECT'
                                        WHEN N'ReadProcWrite'   THEN N'SELECT'
                                    END
               END
               + N' ON OBJECT::' + QUOTENAME(a.SchemaName) + N'.' + QUOTENAME(a.TableName) + N' TO dp_app;'
        FROM security.TableAccess a
        WHERE a.AppAccess <> N'None'
        ORDER BY a.SchemaName, a.TableName;

        -- 3. EXECUTE on listed procedures and on the user-defined types (e.g. table types) their parameters use.
        INSERT @Stmts (Sql)
        SELECT N'GRANT EXECUTE ON OBJECT::' + QUOTENAME(SchemaName) + N'.' + QUOTENAME(ProcName) + N' TO dp_app;'
        FROM security.ProcAccess
        ORDER BY SchemaName, ProcName;

        INSERT @Stmts (Sql)
        SELECT N'GRANT EXECUTE ON TYPE::' + QUOTENAME(SCHEMA_NAME(ty.schema_id)) + N'.' + QUOTENAME(ty.name) + N' TO dp_app;'
        FROM (SELECT DISTINCT prm.user_type_id
              FROM security.ProcAccess pa
              JOIN sys.parameters prm ON prm.object_id = OBJECT_ID(QUOTENAME(pa.SchemaName) + N'.' + QUOTENAME(pa.ProcName), N'P')) u
        JOIN sys.types ty ON ty.user_type_id = u.user_type_id AND ty.is_user_defined = 1
        ORDER BY SCHEMA_NAME(ty.schema_id), ty.name;

        -- 4. Column-level DENYs last, so they override the table grants.
        INSERT @Stmts (Sql)
        SELECT N'DENY ' + Permission + N' ON OBJECT::' + QUOTENAME(SchemaName) + N'.' + QUOTENAME(TableName)
               + N'(' + QUOTENAME(ColumnName) + N') TO dp_app;'
        FROM security.ColumnDeny
        ORDER BY SchemaName, TableName, ColumnName, Permission;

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
