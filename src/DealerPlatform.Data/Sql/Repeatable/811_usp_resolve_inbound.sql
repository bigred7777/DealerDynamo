CREATE OR ALTER PROCEDURE integration.usp_ResolveInbound @Kind nvarchar(32), @Address nvarchar(320)
AS
BEGIN
    SET NOCOUNT ON;
    -- Addresses are stored normalised (lower-case); normalise the caller's value the same way.
    SELECT TenantId, RooftopId, InboundAddressId
    FROM integration.InboundRoute
    WHERE Kind = @Kind AND Address = LOWER(LTRIM(RTRIM(@Address)));
END
