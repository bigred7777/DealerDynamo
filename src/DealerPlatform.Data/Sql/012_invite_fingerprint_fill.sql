-- People data encryption Task 7 (rollout step (c)): every invitation gets its person's address fingerprint, executed by migration
-- IdentityInviteFingerprintRequired before identity.Invite.EmailFingerprint becomes NOT NULL. Runs after PeopleEncryptedRequired, so
-- every person has a fingerprint. Per dealership, for invitations that have none yet:
-- * a used invitation of an existing person gets the person's fingerprint;
-- * an unused one gets it only where its address is still the person's (Invite.Email = User.Email, the comparison acceptance made until
--   now: an invitation is void once the person's address changes);
-- * then the dealership's invitations still without one are deleted: unused ones whose address no longer matches, and those whose person
--   no longer exists (neither could ever be accepted). Orphans are deleted only in a dealership whose people are visible, so a session that
--   sees no person deletes nothing; anything left without a fingerprint then makes the NOT NULL step fail and the migration refuses.
-- Never a delete across dealerships. Prints counts only (no ids, no addresses).
--
-- identity.Invite is outside row-level security, platform.[User] is not: the script visits each dealership with its id in SESSION_CONTEXT
-- as 010_chat_support_backfill.sql does (dealership list read by a transient, login-less member of dp_platform; context cleared at the
-- end), in one transaction of its own with XACT_ABORT on (the caller's setting is restored).
DECLARE @XactAbortWasOn bit = IIF(@@OPTIONS & 16384 = 16384, 1, 0);
SET XACT_ABORT ON;
BEGIN TRANSACTION;

DECLARE @Tenants TABLE (Id uniqueidentifier NOT NULL PRIMARY KEY);
CREATE USER [dp_migration_invite_fill] WITHOUT LOGIN;
ALTER ROLE dp_platform ADD MEMBER [dp_migration_invite_fill];
EXECUTE AS USER = N'dp_migration_invite_fill';
INSERT @Tenants (Id) SELECT Id FROM platform.Tenant;
REVERT;
ALTER ROLE dp_platform DROP MEMBER [dp_migration_invite_fill];
DROP USER [dp_migration_invite_fill];

DECLARE @Filled int = 0, @Void int = 0, @Orphans int = 0;
DECLARE @TenantId uniqueidentifier;
DECLARE tenants CURSOR LOCAL FAST_FORWARD FOR SELECT Id FROM @Tenants ORDER BY Id;
OPEN tenants;
FETCH NEXT FROM tenants INTO @TenantId;
WHILE @@FETCH_STATUS = 0
BEGIN
    EXEC sys.sp_set_session_context @key = N'TenantId', @value = @TenantId;

    UPDATE i
    SET i.EmailFingerprint = u.EmailFingerprint
    FROM [identity].Invite AS i
    JOIN platform.[User] AS u ON u.TenantId = i.TenantId AND u.Id = i.UserId
    WHERE i.TenantId = @TenantId AND i.EmailFingerprint IS NULL AND u.EmailFingerprint IS NOT NULL
      AND (i.UsedAt IS NOT NULL OR i.Email = u.Email);
    SET @Filled += @@ROWCOUNT;

    -- Unused, with a person whose address is no longer the invitation's.
    DELETE i
    FROM [identity].Invite AS i
    WHERE i.TenantId = @TenantId AND i.EmailFingerprint IS NULL AND i.UsedAt IS NULL
      AND EXISTS (SELECT 1 FROM platform.[User] AS u WHERE u.TenantId = i.TenantId AND u.Id = i.UserId);
    SET @Void += @@ROWCOUNT;

    -- Whose person no longer exists, in a dealership whose people this session sees.
    IF EXISTS (SELECT 1 FROM platform.[User] WHERE TenantId = @TenantId)
    BEGIN
        DELETE i
        FROM [identity].Invite AS i
        WHERE i.TenantId = @TenantId AND i.EmailFingerprint IS NULL
          AND NOT EXISTS (SELECT 1 FROM platform.[User] AS u WHERE u.TenantId = i.TenantId AND u.Id = i.UserId);
        SET @Orphans += @@ROWCOUNT;
    END;

    FETCH NEXT FROM tenants INTO @TenantId;
END;
CLOSE tenants;
DEALLOCATE tenants;
EXEC sys.sp_set_session_context @key = N'TenantId', @value = NULL;

COMMIT TRANSACTION;
IF @XactAbortWasOn = 0
    SET XACT_ABORT OFF;

PRINT FORMATMESSAGE(N'Invitations: %d given their person''s fingerprint, %d void (address changed) and %d orphaned deleted.', @Filled, @Void, @Orphans);
