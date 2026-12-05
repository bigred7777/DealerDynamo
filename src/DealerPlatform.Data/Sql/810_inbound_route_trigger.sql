CREATE OR ALTER TRIGGER integration.trg_InboundAddress_Route ON integration.InboundAddress
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    -- Same shape as web.trg_SiteDomain_Route: retire the routes of all touched rows, re-add the active ones.
    DELETE r
    FROM integration.InboundRoute r
    WHERE r.InboundAddressId IN (SELECT Id FROM deleted)
       OR r.InboundAddressId IN (SELECT Id FROM inserted);

    INSERT integration.InboundRoute (Kind, Address, TenantId, RooftopId, InboundAddressId)
    SELECT i.Kind, i.Address, i.TenantId, i.RooftopId, i.Id
    FROM inserted i
    WHERE i.IsDeleted = 0;
END
