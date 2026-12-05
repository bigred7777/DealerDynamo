-- Ruling R14: an identity subject routes pre-tenant logins (platform.IdentityRoute), so linking one is a privileged write
-- (platform.usp_LinkIdentity, dp_platform only). Users are created unlinked; dp_app is also denied UPDATE on the column
-- (security.ColumnDeny). Applies to every login, like parts.trg_PartStock_InsertGuard. It fires first, so a subject that is already
-- routed elsewhere is refused here rather than by trg_User_IdentityRoute's primary-key violation, which would reveal that another
-- tenant holds it. (ALTER TRIGGER drops a First setting, so the order is re-set every time this script is applied.)
CREATE OR ALTER TRIGGER platform.trg_User_InsertGuard ON platform.[User]
AFTER INSERT
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM inserted WHERE IdentityProviderSubject IS NOT NULL)
        THROW 50043, N'platform.User rows are created without IdentityProviderSubject: link the identity with platform.usp_LinkIdentity.', 1;
END
GO
EXEC sys.sp_settriggerorder @triggername = N'platform.trg_User_InsertGuard', @order = N'First', @stmttype = N'INSERT';
