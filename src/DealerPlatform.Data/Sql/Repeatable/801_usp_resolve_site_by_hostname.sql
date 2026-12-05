CREATE OR ALTER PROCEDURE web.usp_ResolveSiteByHostname @Hostname nvarchar(253)
AS
BEGIN
    SET NOCOUNT ON;
    -- Hostnames are stored lower-case; normalise the caller's value so a Host header's casing cannot cause a miss.
    SELECT TenantId, SiteId
    FROM web.HostnameRoute
    WHERE Hostname = LOWER(LTRIM(RTRIM(@Hostname)));
END
