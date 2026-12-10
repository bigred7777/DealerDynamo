-- Sets platform.Tenant.TrialEndsAt (UTC, NULL clears it) of the tenant in SESSION_CONTEXT. A helper of
-- platform.usp_SetTenantStatus only, which EXECs it inside its own transaction (status, trial end date and audit row commit or roll
-- back together) and decides the value (kept for Trial, NULL for every other status); it writes no audit row of its own.
-- Split out of usp_SetTenantStatus (Sql/README.md, "Repeatables must tolerate older schemas", third option): usp_SetTenantStatus is
-- EXEC'd by migration OperatorProcs before the column exists, so it references only this procedure (deferred name resolution, guarded
-- by COL_LENGTH on the column), and only migration PlatformTenantTrialEndsAt, which adds the column, EXECs this script.
-- No grants to anyone and not in security.ProcAccess: reached only through usp_SetTenantStatus's ownership chain (same owner).
-- Errors: 50040 no tenant in SESSION_CONTEXT.
CREATE OR ALTER PROCEDURE platform.usp_SetTenantTrialEndsAt
    @TrialEndsAt DATETIME2(3) NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    IF @TenantId IS NULL
        THROW 50040, N'platform.usp_SetTenantTrialEndsAt: no TenantId in SESSION_CONTEXT.', 1;

    UPDATE platform.Tenant SET TrialEndsAt = @TrialEndsAt WHERE Id = @TenantId;
END
