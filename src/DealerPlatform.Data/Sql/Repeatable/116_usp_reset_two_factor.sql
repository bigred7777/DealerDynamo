-- Resets the two-factor sign-in of one person of the caller's tenant (account recovery Task 1, spec R6): removes the account's
-- authenticator key and every recovery code, turns two-factor off and changes the security stamp (every session and hub connection of
-- the account ends at its next revalidation) and the concurrency stamp (a code check or recovery-code redeem that read the account
-- before this commit cannot save afterwards, so it cannot complete a sign-in). The password, the lockout and the authenticator's
-- last-used time step (TotpLastStep, replay protection) are not touched. Returns only an outcome code: never the account id, a key or
-- a code. Meant to run inside the caller's transaction (the People write, with its audit row), so both commit or roll back together.
-- EXECUTE for dp_app through security.ProcAccess (Accounts migration IdentityTwoFactorReset); dp_platform reaches it through its dp_app
-- membership (the staff console, with the tenant pinned). No EXECUTE AS: it reads platform.[User] (RLS applies: the caller's tenant
-- context) and the RLS-excluded, ProcOnly platform.IdentityRoute, and writes [identity].Account and [identity].AccountToken, by
-- ownership chaining (both schemas are owned by dbo). The tenant comes only from SESSION_CONTEXT, never a parameter.
-- The token rows are ASP.NET Core Identity's own (UserStoreBase: login provider [AspNetUserStore], names AuthenticatorKey and
-- RecoveryCodes); tests pin them through the real enrolment endpoints and UserManager.
-- @Outcome: 0 reset; 1 no such person in this tenant; 2 the person never joined (no account link); 3 refused, nothing changed: the
-- route does not map the link back to exactly this tenant and person, the account does not exist, or it is a platform operator's.
-- Errors: 50152 no TenantId in SESSION_CONTEXT.
CREATE OR ALTER PROCEDURE [identity].usp_ResetTwoFactor
    @UserId  UNIQUEIDENTIFIER,
    @Outcome INT OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    SET @Outcome = NULL;
    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    IF @TenantId IS NULL
        THROW 50152, N'identity.usp_ResetTwoFactor: no TenantId in SESSION_CONTEXT.', 1;

    DECLARE @Subject NVARCHAR(200), @Found BIT = 0;
    SELECT @Subject = IdentityProviderSubject, @Found = 1
    FROM platform.[User] WITH (UPDLOCK, ROWLOCK)
    WHERE TenantId = @TenantId AND Id = @UserId;
    IF @Found = 0
    BEGIN
        SET @Outcome = 1;
        RETURN;
    END;
    IF @Subject IS NULL
    BEGIN
        SET @Outcome = 2;
        RETURN;
    END;

    -- The route must send this link back to exactly this tenant and person, and to nothing else.
    IF (SELECT COUNT(*) FROM platform.IdentityRoute WHERE IdentityProviderSubject = @Subject) <> 1
       OR NOT EXISTS (SELECT 1 FROM platform.IdentityRoute
                      WHERE IdentityProviderSubject = @Subject AND TenantId = @TenantId AND UserId = @UserId)
    BEGIN
        SET @Outcome = 3;
        RETURN;
    END;

    DECLARE @AccountId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, @Subject);
    IF @AccountId IS NULL
       OR LOWER(CONVERT(NVARCHAR(36), @AccountId)) <> @Subject
       OR NOT EXISTS (SELECT 1 FROM [identity].Account WITH (UPDLOCK, ROWLOCK) WHERE Id = @AccountId AND IsPlatformOperator = 0)
    BEGIN
        SET @Outcome = 3;
        RETURN;
    END;

    BEGIN TRANSACTION;

    UPDATE [identity].Account
    SET TwoFactorEnabled = 0,
        SecurityStamp = CONVERT(NVARCHAR(100), CRYPT_GEN_RANDOM(20), 2),
        ConcurrencyStamp = LOWER(CONVERT(NVARCHAR(36), NEWID()))
    WHERE Id = @AccountId AND IsPlatformOperator = 0;

    DELETE [identity].AccountToken
    WHERE UserId = @AccountId
      AND LoginProvider = N'[AspNetUserStore]'
      AND Name IN (N'AuthenticatorKey', N'RecoveryCodes');

    COMMIT TRANSACTION;
    SET @Outcome = 0;
END
