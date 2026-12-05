CREATE OR ALTER TRIGGER web.trg_SiteDomain_Route ON web.SiteDomain
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    -- Drop the routes of every touched domain (set-based, any number of rows), then re-add from the new state. A domain is
    -- routed only while verified and not deleted, so an unverified claim never captures traffic. Two active domains cannot share
    -- a hostname (filtered unique index), so the route's primary key cannot be violated by a legitimate change.
    DELETE r
    FROM web.HostnameRoute r
    WHERE r.SiteDomainId IN (SELECT Id FROM deleted)
       OR r.SiteDomainId IN (SELECT Id FROM inserted);

    INSERT web.HostnameRoute (Hostname, TenantId, SiteId, SiteDomainId)
    SELECT i.Hostname, i.TenantId, i.SiteId, i.Id
    FROM inserted i
    WHERE i.VerifiedAt IS NOT NULL AND i.IsDeleted = 0;
END
