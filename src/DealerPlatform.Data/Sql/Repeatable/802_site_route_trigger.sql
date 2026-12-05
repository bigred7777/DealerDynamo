CREATE OR ALTER TRIGGER web.trg_Site_Route ON web.Site
AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT UPDATE(IsDeleted) RETURN;

    -- Sites whose IsDeleted flag went 0 -> 1: retire all their routes and, ruling R18, forfeit the verification of all their
    -- domains, so undeleting the site restores nothing until the platform verifies each domain again (web.usp_VerifySiteDomain).
    -- The UPDATE fires web.trg_SiteDomain_Route for those domains, which finds nothing left to route. Undelete (1 -> 0) does nothing.
    DELETE r
    FROM web.HostnameRoute r
    JOIN inserted i ON i.Id = r.SiteId AND i.TenantId = r.TenantId
    JOIN deleted d ON d.Id = i.Id
    WHERE i.IsDeleted = 1 AND d.IsDeleted = 0;

    UPDATE sd
    SET VerifiedAt = NULL
    FROM web.SiteDomain sd
    JOIN inserted i ON i.TenantId = sd.TenantId AND i.Id = sd.SiteId
    JOIN deleted d ON d.Id = i.Id
    WHERE i.IsDeleted = 1 AND d.IsDeleted = 0 AND sd.VerifiedAt IS NOT NULL;
END
