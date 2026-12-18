-- Superseded by platform.usp_AcceptInviteLinkV2 (Repeatable/118) and refusing since people data encryption Task 7 (rollout step (c)):
-- every call fails with 50162 and changes nothing. It stays because an applied migration executes this script mid-chain
-- (IdentityLinkProcs); its parameters and its grant (EXECUTE for dp_identity only) stay as they were.
-- Errors: 50162 superseded.
CREATE OR ALTER PROCEDURE platform.usp_AcceptInviteLink
    @InviteId  UNIQUEIDENTIFIER,
    @AccountId UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50162, N'platform.usp_AcceptInviteLink is superseded by platform.usp_AcceptInviteLinkV2.', 1;
END
GO
GRANT EXECUTE ON OBJECT::platform.usp_AcceptInviteLink TO dp_identity;
