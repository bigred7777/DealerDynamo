-- RLS predicate functions. A NULL or missing SESSION_CONTEXT TenantId never matches, so a session without a
-- tenant sees no rows and cannot write any (Review Focus 2).
CREATE FUNCTION security.fn_TenantPredicate(@TenantId uniqueidentifier)
RETURNS TABLE
WITH SCHEMABINDING
AS
RETURN SELECT 1 AS ok
       WHERE @TenantId = CAST(SESSION_CONTEXT(N'TenantId') AS uniqueidentifier);
GO
-- platform.OutboxMessage / platform.InboxMessage, all four predicates: the relay works across tenants.
CREATE FUNCTION security.fn_TenantOrRelayPredicate(@TenantId uniqueidentifier)
RETURNS TABLE
WITH SCHEMABINDING
AS
RETURN SELECT 1 AS ok
       WHERE @TenantId = CAST(SESSION_CONTEXT(N'TenantId') AS uniqueidentifier)
          OR IS_MEMBER(N'dp_relay') = 1;
GO
-- platform.Tenant FILTER only (bound to Id): the operator console lists tenants. Block predicates stay tenant-only.
CREATE FUNCTION security.fn_TenantOrPlatformPredicate(@TenantId uniqueidentifier)
RETURNS TABLE
WITH SCHEMABINDING
AS
RETURN SELECT 1 AS ok
       WHERE @TenantId = CAST(SESSION_CONTEXT(N'TenantId') AS uniqueidentifier)
          OR IS_MEMBER(N'dp_platform') = 1;
