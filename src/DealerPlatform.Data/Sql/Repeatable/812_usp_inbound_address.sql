-- Inbound addresses route pre-tenant mail, SMS and webhooks (integration.InboundRoute), so they are platform-assigned (ruling R14):
-- dp_app may only read integration.InboundAddress. Both procedures are EXECUTE for dp_platform only, never listed in
-- security.ProcAccess, and act only inside the tenant in SESSION_CONTEXT.
-- Errors: 50040 no tenant in SESSION_CONTEXT; 50041 rooftop / address not found in this tenant. An address already active
-- anywhere fails on the (Kind, Address) unique index (2601); a malformed one on CK_InboundAddress_Address_Normalised (547).
CREATE OR ALTER PROCEDURE integration.usp_AssignInboundAddress
    @RooftopId        UNIQUEIDENTIFIER,
    @Kind             NVARCHAR(32),
    @Address          NVARCHAR(320),
    @Purpose          NVARCHAR(40),
    @InboundAddressId UNIQUEIDENTIFIER = NULL OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    DECLARE @UserId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'UserId'));
    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    IF @TenantId IS NULL
        THROW 50040, N'integration.usp_AssignInboundAddress: no TenantId in SESSION_CONTEXT.', 1;
    IF NOT EXISTS (SELECT 1 FROM platform.Rooftop WHERE TenantId = @TenantId AND Id = @RooftopId)
        THROW 50041, N'integration.usp_AssignInboundAddress: rooftop not found in this tenant.', 1;

    -- Sequential ids, like EF's generator, keep inserts at the end of the (TenantId, Id) clustered index.
    DECLARE @Ids TABLE (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWSEQUENTIALID(), Dummy BIT NOT NULL);
    INSERT @Ids (Dummy) VALUES (0);
    SELECT @InboundAddressId = Id FROM @Ids;

    -- Stored normalised, as integration.usp_ResolveInbound looks it up.
    INSERT integration.InboundAddress (Id, TenantId, RooftopId, Kind, Address, Purpose, IsDeleted, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    VALUES (@InboundAddressId, @TenantId, @RooftopId, @Kind, LOWER(LTRIM(RTRIM(@Address))), @Purpose, 0, @Now, @Now, @UserId, @UserId);
END
GO
GRANT EXECUTE ON OBJECT::integration.usp_AssignInboundAddress TO dp_platform;
GO
-- Retires an address (soft delete); trg_InboundAddress_Route drops its route and the address becomes assignable again.
CREATE OR ALTER PROCEDURE integration.usp_RetireInboundAddress
    @InboundAddressId UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    IF @TenantId IS NULL
        THROW 50040, N'integration.usp_RetireInboundAddress: no TenantId in SESSION_CONTEXT.', 1;

    UPDATE integration.InboundAddress
    SET IsDeleted = 1,
        UpdatedAt = SYSUTCDATETIME(),
        UpdatedBy = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'UserId'))
    WHERE TenantId = @TenantId AND Id = @InboundAddressId AND IsDeleted = 0;
    IF @@ROWCOUNT = 0
        THROW 50041, N'integration.usp_RetireInboundAddress: active address not found in this tenant.', 1;
END
GO
GRANT EXECUTE ON OBJECT::integration.usp_RetireInboundAddress TO dp_platform;
