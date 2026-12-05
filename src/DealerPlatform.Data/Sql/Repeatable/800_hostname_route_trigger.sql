CREATE OR ALTER TRIGGER web.trg_SiteDomain_Route ON web.SiteDomain
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    -- Ruling R18: a soft delete forfeits verification. IsDeleted 0 -> 1 clears VerifiedAt, so undeleting never revives a route
    -- on its own (the hostname may have been verified by another tenant meanwhile): the platform must verify again through
    -- web.usp_VerifySiteDomain. The trigger writes the column through ownership chaining, so dp_app's column DENY on VerifiedAt
    -- does not stop it. With RECURSIVE_TRIGGERS ON this UPDATE re-fires the trigger, which is then a no-op (no 0 -> 1 change).
    UPDATE sd
    SET VerifiedAt = NULL
    FROM web.SiteDomain sd
    JOIN inserted i ON i.Id = sd.Id
    JOIN deleted d ON d.Id = i.Id
    WHERE i.IsDeleted = 1 AND d.IsDeleted = 0 AND sd.VerifiedAt IS NOT NULL;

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
