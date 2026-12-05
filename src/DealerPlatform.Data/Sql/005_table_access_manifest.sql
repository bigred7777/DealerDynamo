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
