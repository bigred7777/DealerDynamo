CREATE OR ALTER PROCEDURE platform.usp_ResolveIdentity @Subject nvarchar(200)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TenantId, UserId
    FROM platform.IdentityRoute
    WHERE IdentityProviderSubject = @Subject;
END
