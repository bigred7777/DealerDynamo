-- Database roles. Logins are mapped to these per environment (tests: SqlServerFixture).
--   dp_app       the application; permissions are exactly security.TableAccess / ProcAccess / ColumnDeny (usp_ApplyGrants).
--   dp_relay     outbox/inbox relay; reads and marks every tenant's messages (fn_TenantOrRelayPredicate), nothing else.
--   dp_platform  operator console; a member of dp_app (so it has exactly what dp_app has) plus SELECT on
--                platform.Tenant, whose FILTER predicate lets it list every tenant.
--   dp_migrator  schema changes; db_owner.
IF DATABASE_PRINCIPAL_ID(N'dp_app') IS NULL
    CREATE ROLE dp_app AUTHORIZATION dbo;
IF DATABASE_PRINCIPAL_ID(N'dp_relay') IS NULL
    CREATE ROLE dp_relay AUTHORIZATION dbo;
IF DATABASE_PRINCIPAL_ID(N'dp_platform') IS NULL
    CREATE ROLE dp_platform AUTHORIZATION dbo;
IF DATABASE_PRINCIPAL_ID(N'dp_migrator') IS NULL
    CREATE ROLE dp_migrator AUTHORIZATION dbo;

IF IS_ROLEMEMBER(N'dp_app', N'dp_platform') = 0
    ALTER ROLE dp_app ADD MEMBER dp_platform;
IF IS_ROLEMEMBER(N'db_owner', N'dp_migrator') = 0
    ALTER ROLE db_owner ADD MEMBER dp_migrator;

GRANT SELECT, UPDATE ON OBJECT::platform.OutboxMessage TO dp_relay;
GRANT SELECT, UPDATE ON OBJECT::platform.InboxMessage TO dp_relay;
-- The relay passes every predicate on these tables, so stop it from moving a message to another tenant.
DENY UPDATE ON OBJECT::platform.OutboxMessage (TenantId) TO dp_relay;
DENY UPDATE ON OBJECT::platform.InboxMessage (TenantId) TO dp_relay;
GRANT SELECT ON OBJECT::platform.Tenant TO dp_platform;
