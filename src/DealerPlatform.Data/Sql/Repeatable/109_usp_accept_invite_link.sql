-- Links a new account to the invited user: sets platform.[User].IdentityProviderSubject (the account id, lower-case "D" format;
-- trg_User_IdentityRoute adds the route usp_ResolveIdentity reads) and Status = Active, and marks the invite used, atomically.
-- EXECUTE for dp_identity only (InviteService, inside the transaction that created the account). Privileged path for the subject
-- column (ruling R14): dp_app is denied it, and procedures bypass the EF denied-column interceptor.
-- Requires NO tenant context, then pins the invite's tenant in SESSION_CONTEXT read-only so RLS admits the user update. That
-- setting outlives the call: the caller must not reuse the connection (closing it returns it to the pool, which resets it).
-- Errors: 50046 invite unknown, used, expired or revoked; the user is no longer Invited, already linked, or its address changed;
-- or the account is unknown or a platform operator. 50047 a tenant is already set in SESSION_CONTEXT.
CREATE OR ALTER PROCEDURE platform.usp_AcceptInviteLink
    @InviteId  UNIQUEIDENTIFIER,
    @AccountId UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF SESSION_CONTEXT(N'TenantId') IS NOT NULL
        THROW 50047, N'platform.usp_AcceptInviteLink: must be called without a tenant in SESSION_CONTEXT.', 1;

    DECLARE @TenantId UNIQUEIDENTIFIER, @UserId UNIQUEIDENTIFIER, @Email NVARCHAR(320);
    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @Subject NVARCHAR(200) = LOWER(CONVERT(NVARCHAR(36), @AccountId));

    BEGIN TRANSACTION;

    -- Claims the invite first: a concurrent call for the same invite waits on this row and then finds it used.
    UPDATE [identity].Invite
    SET UsedAt = @Now, @TenantId = TenantId, @UserId = UserId, @Email = Email
    WHERE Id = @InviteId AND UsedAt IS NULL AND ExpiresAt > @Now;
    IF @@ROWCOUNT = 0
        THROW 50046, N'platform.usp_AcceptInviteLink: the invite is not valid.', 1;

    IF NOT EXISTS (SELECT 1 FROM [identity].Account WHERE Id = @AccountId AND IsPlatformOperator = 0)
        THROW 50046, N'platform.usp_AcceptInviteLink: the invite is not valid.', 1;

    EXEC sys.sp_set_session_context @key = N'TenantId', @value = @TenantId, @read_only = 1;

    UPDATE platform.[User]
    SET IdentityProviderSubject = @Subject,
        Status = N'Active',
        UpdatedAt = @Now,
        UpdatedBy = @UserId
    WHERE TenantId = @TenantId AND Id = @UserId
      AND Status = N'Invited' AND IdentityProviderSubject IS NULL AND Email = @Email;
    IF @@ROWCOUNT = 0
        THROW 50046, N'platform.usp_AcceptInviteLink: the invite is not valid.', 1;

    COMMIT TRANSACTION;
END
GO
GRANT EXECUTE ON OBJECT::platform.usp_AcceptInviteLink TO dp_identity;
