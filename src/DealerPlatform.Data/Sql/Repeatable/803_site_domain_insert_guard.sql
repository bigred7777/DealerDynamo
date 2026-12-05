-- Ruling R14: a verified hostname routes pre-tenant web traffic (web.HostnameRoute), so verification is a privileged write
-- (web.usp_VerifySiteDomain, dp_platform only). Domains are created unverified; dp_app is also denied UPDATE on VerifiedAt and
-- Hostname (security.ColumnDeny: renaming a verified domain would re-route it, so a new hostname is a new row). Fires first, before
-- trg_SiteDomain_Route (ALTER TRIGGER drops a First setting, so the order is re-set every time this script is applied).
CREATE OR ALTER TRIGGER web.trg_SiteDomain_InsertGuard ON web.SiteDomain
AFTER INSERT
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM inserted WHERE VerifiedAt IS NOT NULL)
        THROW 50042, N'web.SiteDomain rows are created unverified: verification goes through web.usp_VerifySiteDomain.', 1;
END
GO
EXEC sys.sp_settriggerorder @triggername = N'web.trg_SiteDomain_InsertGuard', @order = N'First', @stmttype = N'INSERT';
