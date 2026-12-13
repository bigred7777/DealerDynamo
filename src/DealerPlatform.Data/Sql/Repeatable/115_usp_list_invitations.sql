-- Lists the open (unused) invitations of the caller's tenant, for the dealer's People page (user management Task 2): which user each
-- belongs to and when it expires, nothing else (never the token hash, the address it was sent to or the row id). Expired invitations are
-- listed too: the page says so. identity.usp_CreateInvite keeps at most one unused invitation per user, so a user appears at most once.
-- EXECUTE for dp_app through security.ProcAccess (migration PlatformListInvitations); dp_platform reaches it through its dp_app membership.
-- No EXECUTE AS: it reads the ProcOnly, RLS-excluded [identity].Invite by ownership chaining (both schemas have the same owner), so the
-- tenant comes only from SESSION_CONTEXT, never a parameter. @UserId NULL lists every user; otherwise only that user's invitation.
-- Errors: 50150 no TenantId in SESSION_CONTEXT.
CREATE OR ALTER PROCEDURE platform.usp_ListInvitations
    @UserId UNIQUEIDENTIFIER = NULL
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    IF @TenantId IS NULL
        THROW 50150, N'platform.usp_ListInvitations: no TenantId in SESSION_CONTEXT.', 1;

    SELECT i.UserId, i.ExpiresAt
    FROM [identity].Invite i
    WHERE i.TenantId = @TenantId
      AND i.UsedAt IS NULL
      AND (@UserId IS NULL OR i.UserId = @UserId);
END
