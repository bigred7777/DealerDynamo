CREATE OR ALTER TRIGGER platform.trg_User_IdentityRoute ON platform.[User]
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    -- An UPDATE that leaves the subject column out cannot change any route.
    IF EXISTS (SELECT 1 FROM deleted) AND EXISTS (SELECT 1 FROM inserted) AND NOT UPDATE(IdentityProviderSubject)
        RETURN;

    -- Drop routes of every touched user, then re-add from the new state. A subject already routed to a
    -- different user violates the route's primary key, which rolls back the user change.
    DELETE r
    FROM platform.IdentityRoute r
    WHERE r.UserId IN (SELECT Id FROM deleted)
       OR r.UserId IN (SELECT Id FROM inserted);

    INSERT platform.IdentityRoute (IdentityProviderSubject, TenantId, UserId)
    SELECT i.IdentityProviderSubject, i.TenantId, i.Id
    FROM inserted i
    WHERE i.IdentityProviderSubject IS NOT NULL;
END
