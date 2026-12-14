-- People data encryption (rollout step (a)): successor of platform.usp_AcceptInviteLink (Repeatable/109), which an applied migration
-- executes mid-chain. Same contract and errors: links a new account to the invited user (IdentityProviderSubject = the account id,
-- lower-case "D" format; Status = Active) and marks the invite used, atomically. @EmailFingerprint is the fingerprint of the account's
-- address, computed by the caller; the procedure never sees an address it was not already holding.
-- Matching (rulings of 14 Dec 2026), for the mixed period while people are converted: every side (the invitation, the person) that holds
-- a fingerprint must equal @EmailFingerprint; where either side holds none, the person's Email must also equal the invitation's Email, as
-- today. A NULL @EmailFingerprint fails every fingerprint check that applies. Task 7 makes it fingerprint only.
-- EXECUTE for dp_identity only (inline below). Requires NO tenant context, then pins the invite's tenant in SESSION_CONTEXT read-only so
-- RLS admits the user update; the caller must not reuse the connection. Locks in the order of usp_AcceptInviteLink: the invite row, then
-- the person.
-- Errors: 50046 invite unknown, used, expired or revoked; the user is no longer Invited, already linked, or its address or fingerprint
-- does not match; or the account is unknown or a platform operator. 50047 a tenant is already set in SESSION_CONTEXT.
CREATE OR ALTER PROCEDURE platform.usp_AcceptInviteLinkV2
    @InviteId         UNIQUEIDENTIFIER,
    @AccountId        UNIQUEIDENTIFIER,
    @EmailFingerprint BINARY(32)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF SESSION_CONTEXT(N'TenantId') IS NOT NULL
        THROW 50047, N'platform.usp_AcceptInviteLinkV2: must be called without a tenant in SESSION_CONTEXT.', 1;

    DECLARE @TenantId UNIQUEIDENTIFIER, @UserId UNIQUEIDENTIFIER, @Email NVARCHAR(320), @InviteFingerprint BINARY(32);
    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @Subject NVARCHAR(200) = LOWER(CONVERT(NVARCHAR(36), @AccountId));

    BEGIN TRANSACTION;

    -- Claims the invite first: a concurrent call for the same invite waits on this row and then finds it used.
    UPDATE [identity].Invite
    SET UsedAt = @Now, @TenantId = TenantId, @UserId = UserId, @Email = Email, @InviteFingerprint = EmailFingerprint
    WHERE Id = @InviteId AND UsedAt IS NULL AND ExpiresAt > @Now;
    IF @@ROWCOUNT = 0
        THROW 50046, N'platform.usp_AcceptInviteLinkV2: the invite is not valid.', 1;

    -- The invitation's side: where it holds a fingerprint, it must be the account's.
    IF @InviteFingerprint IS NOT NULL AND (@EmailFingerprint IS NULL OR @InviteFingerprint <> @EmailFingerprint)
        THROW 50046, N'platform.usp_AcceptInviteLinkV2: the invite is not valid.', 1;

    IF NOT EXISTS (SELECT 1 FROM [identity].Account WHERE Id = @AccountId AND IsPlatformOperator = 0)
        THROW 50046, N'platform.usp_AcceptInviteLinkV2: the invite is not valid.', 1;

    EXEC sys.sp_set_session_context @key = N'TenantId', @value = @TenantId, @read_only = 1;

    -- The person's side: where it holds a fingerprint, it must be the account's; where either side holds none, the plain addresses decide too.
    UPDATE platform.[User]
    SET IdentityProviderSubject = @Subject,
        Status = N'Active',
        UpdatedAt = @Now,
        UpdatedBy = @UserId
    WHERE TenantId = @TenantId AND Id = @UserId
      AND Status = N'Invited' AND IdentityProviderSubject IS NULL
      AND (EmailFingerprint IS NULL OR EmailFingerprint = @EmailFingerprint)
      AND ((EmailFingerprint IS NOT NULL AND @InviteFingerprint IS NOT NULL) OR Email = @Email);
    IF @@ROWCOUNT = 0
        THROW 50046, N'platform.usp_AcceptInviteLinkV2: the invite is not valid.', 1;

    COMMIT TRANSACTION;
END
GO
GRANT EXECUTE ON OBJECT::platform.usp_AcceptInviteLinkV2 TO dp_identity;
