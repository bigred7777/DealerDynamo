-- Superseded by identity.usp_CreateInviteV2 (Repeatable/117) and refusing since people data encryption Task 7 (rollout step (c)): every
-- call fails with 50162 and changes nothing. It stays because applied migrations execute this script mid-chain (AccountStore creates it,
-- security.ProcAccess lists it), and its parameters and grants stay as they were so nothing that names it breaks: EXECUTE for dp_app
-- (security.ProcAccess) and dp_platform (below). It no longer reads platform.[User] or writes [identity].Invite.
-- Errors: 50162 superseded.
CREATE OR ALTER PROCEDURE [identity].usp_CreateInvite
    @UserId   UNIQUEIDENTIFIER,
    @RawToken VARBINARY(32) OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET @RawToken = NULL;
    THROW 50162, N'identity.usp_CreateInvite is superseded by identity.usp_CreateInviteV2.', 1;
END
GO
GRANT EXECUTE ON OBJECT::[identity].usp_CreateInvite TO dp_platform;
