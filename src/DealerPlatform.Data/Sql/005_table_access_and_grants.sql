-- Makes dp_app's permissions match the manifests exactly: revoke everything dp_app holds, then grant what
-- security.TableAccess and security.ProcAccess say, then apply security.ColumnDeny. One transaction, so no
-- session ever observes the gap between revoke and grant, and a failure leaves the previous grants in place.
CREATE OR ALTER PROCEDURE security.usp_ApplyGrants
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @msg nvarchar(2048), @lock int, @i int = 1, @n int, @sql nvarchar(max);
    DECLARE @Stmts TABLE (Seq int IDENTITY(1, 1) PRIMARY KEY, Sql nvarchar(max) NOT NULL);

    IF DATABASE_PRINCIPAL_ID(N'dp_app') IS NULL
        THROW 50020, N'usp_ApplyGrants: role dp_app does not exist.', 1;

    -- Every user table needs a row (fail closed: an unlisted table must not silently keep stale grants).
    SET @msg = (SELECT STRING_AGG(CAST(QUOTENAME(s.name) + N'.' + QUOTENAME(t.name) AS nvarchar(max)), N', ')
                FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
                WHERE t.is_ms_shipped = 0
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
GO
-- Manifest rows for every table that exists at this point (later migrations add rows for their own tables).
INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES
    -- global reference tables
    (N'platform', N'Permission',             N'ReadOnly'),
    (N'platform', N'Plan',                   N'ReadOnly'),
    (N'platform', N'RoleTemplate',           N'ReadOnly'),
    (N'platform', N'RoleTemplatePermission', N'ReadOnly'),
    -- the tenant row itself, and operator-managed tenant state
    (N'platform', N'Tenant',                 N'ReadOnly'),
    (N'platform', N'Subscription',           N'ReadOnly'),
    (N'platform', N'FeatureFlag',            N'ReadOnly'),
    -- append-only logs and messaging (the relay marks messages under its own role)
    (N'platform', N'AuditLog',               N'ReadInsert'),
    (N'platform', N'OutboxMessage',          N'ReadInsert'),
    (N'platform', N'InboxMessage',           N'ReadInsert'),
    -- tenant configuration: rows are deactivated, not deleted
    (N'platform', N'Rooftop',                N'ReadWrite'),
    (N'platform', N'Department',             N'ReadWrite'),
    (N'platform', N'Franchise',              N'ReadWrite'),
    (N'platform', N'TenantSetting',          N'ReadWrite'),
    (N'platform', N'NumberSequence',         N'ReadWrite'),
    -- users, roles, teams and their assignments are managed freely by tenant admins
    (N'platform', N'User',                   N'ReadWriteDelete'),
    (N'platform', N'Role',                   N'ReadWriteDelete'),
    (N'platform', N'RolePermission',         N'ReadWriteDelete'),
    (N'platform', N'Team',                   N'ReadWriteDelete'),
    (N'platform', N'TeamMember',             N'ReadWriteDelete'),
    (N'platform', N'UserRooftopRole',        N'ReadWriteDelete'),
    (N'platform', N'Attachment',             N'ReadWriteDelete'),
    -- routing table: outside RLS, reachable only through platform.usp_ResolveIdentity
    (N'platform', N'IdentityRoute',          N'ProcOnly'),
    -- infrastructure
    (N'security', N'RlsExclusion',           N'None'),
    (N'security', N'TableAccess',            N'None'),
    (N'security', N'ProcAccess',             N'None'),
    (N'security', N'ColumnDeny',             N'None'),
    (N'dbo',      N'__EFMigrationsHistory',  N'None');

INSERT security.ProcAccess (SchemaName, ProcName) VALUES
    (N'platform', N'usp_ResolveIdentity'),
    (N'platform', N'usp_ProvisionTenantRoles');
