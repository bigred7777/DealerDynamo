-- The staff support inbox (chat.SupportInbox, frozen 009; chat plan Task 1). Neither procedure uses EXECUTE AS: both reach the ProcOnly
-- table by ownership chaining (procedure and table are in schema chat, under one owner).
--
-- chat.usp_TouchSupportInbox: called in the transaction that stores a support message. dp_app may EXECUTE it (security.ProcAccess,
-- granted by usp_ApplyGrants); dp_platform reaches it through its dp_app membership (a staff reply runs on an operator connection with
-- the tenant pinned). It acts only on the tenant in SESSION_CONTEXT and takes no tenant parameter. Upsert: one row per tenant.
-- LastMessageAt never moves backwards. @FromDealer = 1 (a dealership user wrote) starts the wait at @LastMessageAt unless one is
-- already running; @FromDealer = 0 (staff replied) ends it.
-- Errors: 50130 no TenantId in SESSION_CONTEXT; 50131 @LastMessageAt or @FromDealer NULL.
CREATE OR ALTER PROCEDURE chat.usp_TouchSupportInbox
    @LastMessageAt DATETIME2(3),
    @FromDealer    BIT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    IF @TenantId IS NULL
        THROW 50130, N'chat.usp_TouchSupportInbox: no TenantId in SESSION_CONTEXT.', 1;
    IF @LastMessageAt IS NULL OR @FromDealer IS NULL
        THROW 50131, N'chat.usp_TouchSupportInbox: @LastMessageAt and @FromDealer are required.', 1;

    BEGIN TRANSACTION;

    -- UPDLOCK + HOLDLOCK (key-range lock on the primary key) so two concurrent first touches of one tenant cannot both insert.
    UPDATE chat.SupportInbox WITH (UPDLOCK, HOLDLOCK)
    SET LastMessageAt = CASE WHEN LastMessageAt > @LastMessageAt THEN LastMessageAt ELSE @LastMessageAt END,
        WaitingSince  = CASE WHEN @FromDealer = 1 THEN ISNULL(WaitingSince, @LastMessageAt) ELSE NULL END
    WHERE TenantId = @TenantId;

    IF @@ROWCOUNT = 0
        INSERT chat.SupportInbox (TenantId, LastMessageAt, WaitingSince)
        VALUES (@TenantId, @LastMessageAt, CASE WHEN @FromDealer = 1 THEN @LastMessageAt END);

    COMMIT TRANSACTION;
END
GO
-- chat.usp_ListSupportInbox: every dealership's inbox row, newest conversation first, for the staff inbox. Privileged: EXECUTE for
-- dp_platform only (below), never listed in security.ProcAccess, so the app login (dp_app) cannot run it.
CREATE OR ALTER PROCEDURE chat.usp_ListSupportInbox
AS
BEGIN
    SET NOCOUNT ON;

    SELECT TenantId, LastMessageAt, WaitingSince
    FROM chat.SupportInbox
    ORDER BY LastMessageAt DESC, TenantId;
END
GO
GRANT EXECUTE ON OBJECT::chat.usp_ListSupportInbox TO dp_platform;
