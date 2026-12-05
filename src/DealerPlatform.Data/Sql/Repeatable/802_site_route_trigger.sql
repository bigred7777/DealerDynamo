CREATE OR ALTER TRIGGER web.trg_Site_Route ON web.Site
AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT UPDATE(IsDeleted) RETURN;

    -- Sites whose IsDeleted flag flipped: 0 -> 1 retires all their routes, 1 -> 0 restores routes of their verified, active domains.
    DELETE r
    FROM web.HostnameRoute r
    JOIN inserted i ON i.Id = r.SiteId AND i.TenantId = r.TenantId
    JOIN deleted d ON d.Id = i.Id
    WHERE i.IsDeleted = 1 AND d.IsDeleted = 0;

    INSERT web.HostnameRoute (Hostname, TenantId, SiteId, SiteDomainId)
    SELECT sd.Hostname, sd.TenantId, sd.SiteId, sd.Id
    FROM inserted i
    JOIN deleted d ON d.Id = i.Id
    JOIN web.SiteDomain sd ON sd.TenantId = i.TenantId AND sd.SiteId = i.Id
    WHERE i.IsDeleted = 0 AND d.IsDeleted = 1
      AND sd.VerifiedAt IS NOT NULL AND sd.IsDeleted = 0;
END
