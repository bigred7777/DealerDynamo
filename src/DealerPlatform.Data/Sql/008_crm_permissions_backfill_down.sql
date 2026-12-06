-- CrmCustomers migration Down (local development only; production is roll-forward): removes every tenant's
-- RolePermission rows for the two CRM permissions, so the migration can then delete the Permission rows they reference.
-- Same per-tenant SESSION_CONTEXT walk as 008_crm_permissions_backfill.sql (RLS hides other tenants' rows).
-- One transaction of its own (nested inside the migration's): all or nothing, the transient user included. XACT_ABORT is
-- switched on for it and the caller's setting is restored after the commit (a SET in a batch outlives the batch).
DECLARE @XactAbortWasOn bit = IIF(@@OPTIONS & 16384 = 16384, 1, 0);
SET XACT_ABORT ON;
BEGIN TRANSACTION;

-- Which tenants exist: platform.Tenant's FILTER predicate shows every tenant only to members of dp_platform (the operator
-- console); the migrator's admin login, with no tenant in SESSION_CONTEXT, sees none. So the list is read as a transient,
-- login-less member of dp_platform, which is removed again in the same transaction (the migration's).
DECLARE @Tenants TABLE (Id uniqueidentifier NOT NULL PRIMARY KEY);
CREATE USER [dp_migration_tenant_list] WITHOUT LOGIN;
ALTER ROLE dp_platform ADD MEMBER [dp_migration_tenant_list];
EXECUTE AS USER = N'dp_migration_tenant_list';
INSERT @Tenants (Id) SELECT Id FROM platform.Tenant;
REVERT;
ALTER ROLE dp_platform DROP MEMBER [dp_migration_tenant_list];
DROP USER [dp_migration_tenant_list];

DECLARE @TenantId uniqueidentifier;
DECLARE tenants CURSOR LOCAL FAST_FORWARD FOR SELECT Id FROM @Tenants ORDER BY Id;
OPEN tenants;
FETCH NEXT FROM tenants INTO @TenantId;
WHILE @@FETCH_STATUS = 0
BEGIN
    EXEC sys.sp_set_session_context @key = N'TenantId', @value = @TenantId;

    DELETE rp
    FROM platform.RolePermission rp
    JOIN platform.Permission p ON p.Id = rp.PermissionId
    WHERE rp.TenantId = @TenantId AND p.Code IN (N'crm.configure', N'campaign.manage');

    FETCH NEXT FROM tenants INTO @TenantId;
END;
CLOSE tenants;
DEALLOCATE tenants;
EXEC sys.sp_set_session_context @key = N'TenantId', @value = NULL;

COMMIT TRANSACTION;
IF @XactAbortWasOn = 0
    SET XACT_ABORT OFF;
