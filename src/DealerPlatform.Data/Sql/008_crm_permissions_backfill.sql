-- CrmCustomers migration (Plan 3 Task 3): tenants onboarded before this migration had their template roles copied by
-- platform.usp_ProvisionTenantRoles without the two new permissions. Give exactly those two permissions to every existing
-- tenant role copied from a template that now holds them (SalesManager, GeneralManager, GroupAdmin), reading the links from
-- platform.RoleTemplatePermission (seeded by the same migration). Nothing else is re-copied, so a permission a tenant removed
-- from a template role stays removed.
--
-- RLS hides and blocks platform.RolePermission rows of every tenant but the one in SESSION_CONTEXT, so the script visits each
-- tenant with its id there (NOT read-only: it changes per tenant) and clears it at the end.
-- Idempotent: an existing (TenantId, RoleId, PermissionId) row is skipped.
-- One transaction of its own (nested inside the migration's): all or nothing, the transient user included. XACT_ABORT is
-- switched on for it and the caller's setting is restored after the commit (a SET in a batch outlives the batch).
DECLARE @XactAbortWasOn bit = IIF(@@OPTIONS & 16384 = 16384, 1, 0);
SET XACT_ABORT ON;
BEGIN TRANSACTION;

DECLARE @Codes TABLE (Code nvarchar(100) PRIMARY KEY);
INSERT @Codes (Code) VALUES (N'crm.configure'), (N'campaign.manage');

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

DECLARE @Now datetime2(3) = SYSUTCDATETIME();
DECLARE @TenantId uniqueidentifier;
DECLARE tenants CURSOR LOCAL FAST_FORWARD FOR SELECT Id FROM @Tenants ORDER BY Id;
OPEN tenants;
FETCH NEXT FROM tenants INTO @TenantId;
WHILE @@FETCH_STATUS = 0
BEGIN
    EXEC sys.sp_set_session_context @key = N'TenantId', @value = @TenantId;

    INSERT platform.RolePermission (Id, TenantId, RoleId, PermissionId, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    SELECT NEWID(), @TenantId, r.Id, rtp.PermissionId, @Now, @Now, NULL, NULL
    FROM platform.Role r
    JOIN platform.RoleTemplate t ON t.Code = r.TemplateCode
    JOIN platform.RoleTemplatePermission rtp ON rtp.RoleTemplateId = t.Id
    JOIN platform.Permission p ON p.Id = rtp.PermissionId
    JOIN @Codes c ON c.Code = p.Code
    WHERE r.TenantId = @TenantId
      AND NOT EXISTS (SELECT 1 FROM platform.RolePermission rp
                      WHERE rp.TenantId = @TenantId AND rp.RoleId = r.Id AND rp.PermissionId = rtp.PermissionId);

    FETCH NEXT FROM tenants INTO @TenantId;
END;
CLOSE tenants;
DEALLOCATE tenants;
EXEC sys.sp_set_session_context @key = N'TenantId', @value = NULL;

COMMIT TRANSACTION;
IF @XactAbortWasOn = 0
    SET XACT_ABORT OFF;
