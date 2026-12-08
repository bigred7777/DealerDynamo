-- Provider webhook route keys (Plan 4 Task 9, spec 7.3/7.4). integration.ProviderWebhookRoute is outside RLS (security.RlsExclusion) and
-- ProcOnly: dp_app reaches it only through these two procedures (EXECUTE from security.ProcAccess; dp_platform, the ops endpoints' login,
-- inherits it as a member of dp_app). The route key reaches the database only as its SHA-256 (the lookup column) and as ciphertext made by the
-- application under the tenant's data key (purpose integration.ProviderWebhookRoute.Key, bound to @Id), which the send adapter decrypts to
-- build each message's status callback URL.
-- Errors: 50040 no tenant in SESSION_CONTEXT; 50041 connection not found in this tenant; 50042 bad key hash; 50043 provider mismatch.

-- Stores a new route key for one of the tenant's connections (the tenant in SESSION_CONTEXT) and retires the connection's previous active
-- key, if any (it still resolves for the resolver's grace, 7 days by default: late delivery receipts). At most one active key per connection (UX_ProviderWebhookRoute_Active). With @OnlyIfNone = 1
-- nothing changes when the connection already has an active key; Created says whether a key was stored.
-- Plan 4 Task 12 fix round 1 (two-phase rotation, so the live key is never retired before the provider has the new URLs):
--   @Stage = 1 stores the new key as STAGED: inserted with RetiredAt = now, so it resolves (for the grace) while the previous key stays the one
--   active key; nothing else changes. @PromoteId (with @ConnectionId and @Provider only) makes that staged key the active one and retires the
--   previous active key, in one transaction. A staged key never promoted simply ages out after the grace. One active key per connection always.
-- Error 50044: @PromoteId is not a STAGED key of that connection: it must be that connection's, currently retired (staged), and retired less
-- than @RetiredGraceHours ago (fix round 2: an old or long-expired key is never brought back).
CREATE OR ALTER PROCEDURE integration.usp_CreateProviderWebhookRoute
    @Id              UNIQUEIDENTIFIER = NULL,
    @KeyHash         BINARY(32) = NULL,
    @ConnectionId    UNIQUEIDENTIFIER,
    @Provider        NVARCHAR(32),
    @KeyCiphertext   VARBINARY(MAX) = NULL,
    @EncryptionKeyId NVARCHAR(100) = NULL,
    @OnlyIfNone      BIT = 0,
    @Stage           BIT = 0,
    @PromoteId       UNIQUEIDENTIFIER = NULL,
    @RetiredGraceHours INT = 168
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @ConnectionProvider NVARCHAR(32);
    IF @TenantId IS NULL
        THROW 50040, N'integration.usp_CreateProviderWebhookRoute: no TenantId in SESSION_CONTEXT.', 1;
    -- Final fix wave (T12): the grace is clamped here to 1 hour .. 90 days (2160 hours), whatever the caller passes (NULL: the default).
    SET @RetiredGraceHours = CASE WHEN @RetiredGraceHours IS NULL THEN 168 WHEN @RetiredGraceHours < 1 THEN 1
                                  WHEN @RetiredGraceHours > 2160 THEN 2160 ELSE @RetiredGraceHours END;
    IF @PromoteId IS NULL AND (@KeyHash IS NULL OR DATALENGTH(@KeyHash) <> 32)
        THROW 50042, N'integration.usp_CreateProviderWebhookRoute: the key hash must be 32 bytes.', 1;

    -- Joins the caller's transaction if there is one. The connection row's update lock serialises concurrent creations for one connection.
    BEGIN TRANSACTION;
    SELECT @ConnectionProvider = Provider
    FROM integration.ProviderConnection WITH (UPDLOCK, HOLDLOCK)
    WHERE TenantId = @TenantId AND Id = @ConnectionId;
    IF @ConnectionProvider IS NULL
        THROW 50041, N'integration.usp_CreateProviderWebhookRoute: connection not found in this tenant.', 1;
    IF @ConnectionProvider <> @Provider
        THROW 50043, N'integration.usp_CreateProviderWebhookRoute: the connection belongs to another provider.', 1;

    IF @PromoteId IS NOT NULL
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM integration.ProviderWebhookRoute
                       WHERE TenantId = @TenantId AND ConnectionId = @ConnectionId AND Id = @PromoteId
                         AND RetiredAt IS NOT NULL AND RetiredAt > DATEADD(HOUR, -@RetiredGraceHours, @Now))
            THROW 50044, N'integration.usp_CreateProviderWebhookRoute: the key to promote is not a staged key of this connection within the grace.', 1;
        UPDATE integration.ProviderWebhookRoute
        SET RetiredAt = @Now
        WHERE TenantId = @TenantId AND ConnectionId = @ConnectionId AND RetiredAt IS NULL AND Id <> @PromoteId;
        UPDATE integration.ProviderWebhookRoute
        SET RetiredAt = NULL
        WHERE TenantId = @TenantId AND ConnectionId = @ConnectionId AND Id = @PromoteId;
        COMMIT TRANSACTION;
        SELECT CAST(1 AS BIT) AS Created;
        RETURN;
    END

    IF @Stage = 1
    BEGIN
        INSERT integration.ProviderWebhookRoute (Id, RouteKeyHash, TenantId, ConnectionId, Provider, KeyCiphertext, EncryptionKeyId, CreatedAt, RetiredAt)
        VALUES (@Id, @KeyHash, @TenantId, @ConnectionId, @Provider, @KeyCiphertext, @EncryptionKeyId, @Now, @Now);
        COMMIT TRANSACTION;
        SELECT CAST(1 AS BIT) AS Created;
        RETURN;
    END

    IF @OnlyIfNone = 1 AND EXISTS (
        SELECT 1 FROM integration.ProviderWebhookRoute
        WHERE TenantId = @TenantId AND ConnectionId = @ConnectionId AND RetiredAt IS NULL)
    BEGIN
        COMMIT TRANSACTION;
        SELECT CAST(0 AS BIT) AS Created;
        RETURN;
    END

    UPDATE integration.ProviderWebhookRoute
    SET RetiredAt = @Now
    WHERE TenantId = @TenantId AND ConnectionId = @ConnectionId AND RetiredAt IS NULL;

    INSERT integration.ProviderWebhookRoute (Id, RouteKeyHash, TenantId, ConnectionId, Provider, KeyCiphertext, EncryptionKeyId, CreatedAt, RetiredAt)
    VALUES (@Id, @KeyHash, @TenantId, @ConnectionId, @Provider, @KeyCiphertext, @EncryptionKeyId, @Now, NULL);
    COMMIT TRANSACTION;

    SELECT CAST(1 AS BIT) AS Created;
END
GO
-- Pre-tenant: the tenant, connection and provider of a route key's hash, run with no tenant in SESSION_CONTEXT. The active key, or a key
-- retired less than @RetiredGraceHours ago (default 168 = 7 days: delivery receipts can arrive late; a route key only routes, the provider's
-- signature is still verified). No row for an unknown (or long-retired) key.
CREATE OR ALTER PROCEDURE integration.usp_ResolveProviderWebhook
    @KeyHash           BINARY(32),
    @RetiredGraceHours INT = 168
AS
BEGIN
    SET NOCOUNT ON;

    SELECT TenantId, ConnectionId, Provider
    FROM integration.ProviderWebhookRoute
    WHERE RouteKeyHash = @KeyHash
      AND (RetiredAt IS NULL OR RetiredAt > DATEADD(HOUR, -@RetiredGraceHours, SYSUTCDATETIME()));
END
GO
-- The active route key of one of the tenant's connections (the tenant in SESSION_CONTEXT), encrypted: no row when it has none.
CREATE OR ALTER PROCEDURE integration.usp_GetProviderWebhookRouteKey
    @ConnectionId UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    IF @TenantId IS NULL
        THROW 50040, N'integration.usp_GetProviderWebhookRouteKey: no TenantId in SESSION_CONTEXT.', 1;

    SELECT Id, KeyCiphertext, EncryptionKeyId
    FROM integration.ProviderWebhookRoute
    WHERE TenantId = @TenantId AND ConnectionId = @ConnectionId AND RetiredAt IS NULL;
END
