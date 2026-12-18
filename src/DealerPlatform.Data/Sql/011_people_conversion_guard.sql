-- People data encryption Task 7 (rollout step (c)): the conversion guard, executed first by migration PeopleEncryptedRequired (and again by
-- Task 8's migration). Refuses with THROW 50160 when any person of any dealership is not fully converted: an encrypted address or name
-- that is NULL or empty, a key id that is NULL or empty, or no fingerprint (the backfill's own "not fully converted" rule, plus empty
-- values). The message names only the number of people and of dealerships: no id, no value. The migration's transaction then rolls back,
-- so nothing of step (c) is applied. The ALTER COLUMN ... NOT NULL that follows would refuse a NULL anyway; this guard makes the refusal
-- clear, and also refuses the empty values that NOT NULL would let through.
--
-- Row-level security hides every person from a migration's session (no tenant in SESSION_CONTEXT), so the script visits each dealership
-- with its id there, as 010_chat_support_backfill.sql does: the dealership list is read as a transient, login-less member of dp_platform,
-- removed again in the same transaction, and SESSION_CONTEXT is cleared at the end. A guard that did not visit each dealership would see
-- nobody and pass on any data. Read only. XACT_ABORT is switched on for its own transaction and the caller's setting is restored.
DECLARE @XactAbortWasOn bit = IIF(@@OPTIONS & 16384 = 16384, 1, 0);
SET XACT_ABORT ON;
BEGIN TRANSACTION;

DECLARE @Tenants TABLE (Id uniqueidentifier NOT NULL PRIMARY KEY);
CREATE USER [dp_migration_people_guard] WITHOUT LOGIN;
ALTER ROLE dp_platform ADD MEMBER [dp_migration_people_guard];
EXECUTE AS USER = N'dp_migration_people_guard';
INSERT @Tenants (Id) SELECT Id FROM platform.Tenant;
REVERT;
ALTER ROLE dp_platform DROP MEMBER [dp_migration_people_guard];
DROP USER [dp_migration_people_guard];

DECLARE @Dealerships int = 0, @People int = 0, @Count int;
DECLARE @TenantId uniqueidentifier;
DECLARE tenants CURSOR LOCAL FAST_FORWARD FOR SELECT Id FROM @Tenants ORDER BY Id;
OPEN tenants;
FETCH NEXT FROM tenants INTO @TenantId;
WHILE @@FETCH_STATUS = 0
BEGIN
    EXEC sys.sp_set_session_context @key = N'TenantId', @value = @TenantId;

    SELECT @Count = COUNT(*)
    FROM platform.[User]
    WHERE TenantId = @TenantId
      AND (EmailEncrypted IS NULL OR DATALENGTH(EmailEncrypted) = 0
           OR DisplayNameEncrypted IS NULL OR DATALENGTH(DisplayNameEncrypted) = 0
           OR EncryptionKeyId IS NULL OR EncryptionKeyId = N''
           OR EmailFingerprint IS NULL);
    IF @Count > 0
        SELECT @Dealerships += 1, @People += @Count;

    FETCH NEXT FROM tenants INTO @TenantId;
END;
CLOSE tenants;
DEALLOCATE tenants;
EXEC sys.sp_set_session_context @key = N'TenantId', @value = NULL;

COMMIT TRANSACTION;
IF @XactAbortWasOn = 0
    SET XACT_ABORT OFF;

IF @People > 0
BEGIN
    DECLARE @Message nvarchar(2048) = FORMATMESSAGE(
        N'People data encryption step (c) refused: %d person(s) in %d dealership(s) are not converted (an encrypted value, the key id or the fingerprint is missing or empty). Run the migrator with the key settings to convert them first. Nothing was changed.',
        @People, @Dealerships);
    THROW 50160, @Message, 1;
END;
