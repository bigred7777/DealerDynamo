-- People data encryption (rollout step (a)): successor of identity.usp_CreateInvite (Repeatable/108), which applied migrations execute
-- mid-chain and which therefore cannot name the new columns. Same contract and errors: creates an invite for a user of the caller's tenant
-- and returns the raw 32-byte token once (only its SHA-256 is stored); earlier unused invites of the user are revoked.
-- Copies the person's Email and EmailFingerprint (NULL until the person is converted) into the invitation. Task 7 drops the plain copy.
-- EXECUTE for dp_app (security.ProcAccess, migration IdentityInviteFingerprint) and dp_platform (inline below, as for usp_CreateInvite);
-- platform.usp_CreateTenantV2's nested call needs no grant (ownership chaining, same owner). Ownership chaining lets it read
-- platform.[User] (RLS still applies: the caller's tenant context) and write [identity].Invite, which dp_app may not touch.
-- Errors: 50040 no TenantId in SESSION_CONTEXT; 50041 user not found in this tenant; 50045 user is not awaiting an invite
-- (not Invited, or already linked to an account).
CREATE OR ALTER PROCEDURE [identity].usp_CreateInviteV2
    @UserId   UNIQUEIDENTIFIER,
    @RawToken VARBINARY(32) OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    SET @RawToken = NULL;
    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    IF @TenantId IS NULL
        THROW 50040, N'identity.usp_CreateInviteV2: no TenantId in SESSION_CONTEXT.', 1;

    DECLARE @Email NVARCHAR(320), @Fingerprint BINARY(32), @Status NVARCHAR(32), @Subject NVARCHAR(200), @Found BIT = 0;
    SELECT @Email = Email, @Fingerprint = EmailFingerprint, @Status = Status, @Subject = IdentityProviderSubject, @Found = 1
    FROM platform.[User]
    WHERE TenantId = @TenantId AND Id = @UserId;
    IF @Found = 0
        THROW 50041, N'identity.usp_CreateInviteV2: user not found in this tenant.', 1;
    IF @Status <> N'Invited' OR @Subject IS NOT NULL
        THROW 50045, N'identity.usp_CreateInviteV2: the user is not awaiting an invite.', 1;

    DECLARE @Raw VARBINARY(32) = CRYPT_GEN_RANDOM(32);
    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();

    BEGIN TRANSACTION;
    DELETE [identity].Invite WHERE TenantId = @TenantId AND UserId = @UserId AND UsedAt IS NULL;
    INSERT [identity].Invite (Id, TokenHash, TenantId, UserId, Email, EmailFingerprint, ExpiresAt, UsedAt, CreatedAt)
    VALUES (NEWID(), HASHBYTES('SHA2_256', @Raw), @TenantId, @UserId, @Email, @Fingerprint, DATEADD(DAY, 7, @Now), NULL, @Now);
    COMMIT TRANSACTION;

    SET @RawToken = @Raw;
END
GO
GRANT EXECUTE ON OBJECT::[identity].usp_CreateInviteV2 TO dp_platform;
