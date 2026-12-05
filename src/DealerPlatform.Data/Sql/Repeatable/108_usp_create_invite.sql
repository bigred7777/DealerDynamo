-- Creates an invite for a user of the caller's tenant and returns the raw 32-byte token once (only its SHA-256 is stored).
-- EXECUTE for dp_app (security.ProcAccess) and dp_platform. The dp_platform grant is kept deliberately (Task 14): the operator
-- console's invite re-send calls this procedure directly on the platform login, and should not depend on dp_platform's membership
-- of dp_app or on the app manifest; platform.usp_CreateTenant's nested call needs no grant (ownership chaining, same owner).
-- Ownership chaining lets it read platform.[User] (RLS still applies: the caller's tenant context) and write [identity].Invite,
-- which dp_app may not touch. Earlier unused invites of the user are revoked, so only the latest link works.
-- Errors: 50040 no TenantId in SESSION_CONTEXT; 50041 user not found in this tenant; 50045 user is not awaiting an invite
-- (not Invited, or already linked to an account).
CREATE OR ALTER PROCEDURE [identity].usp_CreateInvite
    @UserId   UNIQUEIDENTIFIER,
    @RawToken VARBINARY(32) OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    SET @RawToken = NULL;
    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    IF @TenantId IS NULL
        THROW 50040, N'identity.usp_CreateInvite: no TenantId in SESSION_CONTEXT.', 1;

    DECLARE @Email NVARCHAR(320), @Status NVARCHAR(32), @Subject NVARCHAR(200), @Found BIT = 0;
    SELECT @Email = Email, @Status = Status, @Subject = IdentityProviderSubject, @Found = 1
    FROM platform.[User]
    WHERE TenantId = @TenantId AND Id = @UserId;
    IF @Found = 0
        THROW 50041, N'identity.usp_CreateInvite: user not found in this tenant.', 1;
    IF @Status <> N'Invited' OR @Subject IS NOT NULL
        THROW 50045, N'identity.usp_CreateInvite: the user is not awaiting an invite.', 1;

    DECLARE @Raw VARBINARY(32) = CRYPT_GEN_RANDOM(32);
    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();

    BEGIN TRANSACTION;
    DELETE [identity].Invite WHERE TenantId = @TenantId AND UserId = @UserId AND UsedAt IS NULL;
    INSERT [identity].Invite (Id, TokenHash, TenantId, UserId, Email, ExpiresAt, UsedAt, CreatedAt)
    VALUES (NEWID(), HASHBYTES('SHA2_256', @Raw), @TenantId, @UserId, @Email, DATEADD(DAY, 7, @Now), NULL, @Now);
    COMMIT TRANSACTION;

    SET @RawToken = @Raw;
END
GO
GRANT EXECUTE ON OBJECT::[identity].usp_CreateInvite TO dp_platform;
