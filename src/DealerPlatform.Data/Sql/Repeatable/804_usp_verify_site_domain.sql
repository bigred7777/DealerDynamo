-- Marks a domain verified (DNS ownership proved, Plan 4); trg_SiteDomain_Route then routes it, and UX_SiteDomain_Hostname_Verified
-- (2601) rejects it if another tenant already holds the hostname verified. Idempotent: an already verified domain keeps its
-- original VerifiedAt. Privileged (ruling R14): EXECUTE for dp_platform only, never listed in security.ProcAccess. Acts only
-- inside the tenant in SESSION_CONTEXT. A domain of a deleted site cannot be verified (deleting the site forfeited its domains'
-- verification, ruling R18). Errors: 50040 no tenant in SESSION_CONTEXT; 50041 domain not found in this tenant, deleted, or its
-- site is deleted.
CREATE OR ALTER PROCEDURE web.usp_VerifySiteDomain
    @SiteDomainId UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    IF @TenantId IS NULL
        THROW 50040, N'web.usp_VerifySiteDomain: no TenantId in SESSION_CONTEXT.', 1;

    UPDATE web.SiteDomain
    SET VerifiedAt = ISNULL(VerifiedAt, SYSUTCDATETIME()),
        UpdatedAt = SYSUTCDATETIME(),
        UpdatedBy = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'UserId'))
    WHERE TenantId = @TenantId AND Id = @SiteDomainId AND IsDeleted = 0
      AND EXISTS (SELECT 1 FROM web.Site s WHERE s.TenantId = @TenantId AND s.Id = web.SiteDomain.SiteId AND s.IsDeleted = 0);
    IF @@ROWCOUNT = 0
        THROW 50041, N'web.usp_VerifySiteDomain: domain not found in this tenant (or it or its site is deleted).', 1;
END
GO
GRANT EXECUTE ON OBJECT::web.usp_VerifySiteDomain TO dp_platform;
