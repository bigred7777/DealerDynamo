CREATE OR ALTER TRIGGER web.trg_SiteDomain_Route ON web.SiteDomain
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    -- Drop the routes of every touched domain (set-based, any number of rows), then re-add from the new state. A domain is
    -- routed only while it is verified, not deleted and its site is not deleted, so an unverified claim never captures traffic.
    -- Only verified active rows are routed, and a filtered unique index (UX_SiteDomain_Hostname_Verified) allows one such row per
    -- hostname worldwide, so the route's primary key cannot be violated by a legitimate change. The join to web.Site sees the
    -- row because the trigger runs in the writer's session, whose tenant context matches the domain's tenant.
    DELETE r
    FROM web.HostnameRoute r
    WHERE r.SiteDomainId IN (SELECT Id FROM deleted)
       OR r.SiteDomainId IN (SELECT Id FROM inserted);

    INSERT web.HostnameRoute (Hostname, TenantId, SiteId, SiteDomainId)
    SELECT i.Hostname, i.TenantId, i.SiteId, i.Id
    FROM inserted i
    WHERE i.VerifiedAt IS NOT NULL AND i.IsDeleted = 0
      AND EXISTS (SELECT 1 FROM web.Site s WHERE s.TenantId = i.TenantId AND s.Id = i.SiteId AND s.IsDeleted = 0);
END
