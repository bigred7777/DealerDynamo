-- People data encryption Task 8 (rollout step (d), spec E7): old change-log rows of a person hold markers, never a value. Executed by migration
-- PeoplePlaintextRemoved outside its transaction (each batch of rows commits on its own), so it must be, and is, safe to run again: a re-run
-- changes nothing.
--
-- Rows: platform.AuditLog with EntityType = N'User' and Action Insert, Update, Delete or SoftDelete (the audit interceptor's entity changes;
-- the People: and Ops: rows of a person carry ids, role names and the operator only). Keys: Email, DisplayName, IdentityProviderSubject.
-- A key whose value is not JSON null and not already one of the markers <set>, <changed>, <cleared> gets the marker the interceptor writes
-- today (AuditSettings.Marker): Insert <set> in AfterJson; Delete <set> in BeforeJson; Update and SoftDelete (the interceptor writes a soft
-- delete as an update) the same marker on both sides where the key is present, <set> when the before value is null, <cleared> when the
-- after value is null, <changed> otherwise. JSON nulls stay null, a missing key is never added, other keys and other rows are untouched.
-- Values are compared decoded (OPENJSON): the application stores the markers escaped ("\u003Cset\u003E"); JSON_MODIFY writes them unescaped,
-- the same JSON value.
--
-- Row-level security hides every row from a migration's session, so the script visits each dealership with its id in SESSION_CONTEXT, as
-- 010_chat_support_backfill.sql does (dealership list read by a transient, login-less member of dp_platform, removed in the same short
-- transaction; context cleared at the end, also on error). Per dealership and key, at most 1000 rows per transaction, by ascending id after
-- the last one seen. Prints counts only.
DECLARE @XactAbortWasOn bit = IIF(@@OPTIONS & 16384 = 16384, 1, 0);
SET XACT_ABORT ON;

DECLARE @Tenants TABLE (Id uniqueidentifier NOT NULL PRIMARY KEY);
BEGIN TRANSACTION;
CREATE USER [dp_migration_audit_rewrite] WITHOUT LOGIN;
ALTER ROLE dp_platform ADD MEMBER [dp_migration_audit_rewrite];
EXECUTE AS USER = N'dp_migration_audit_rewrite';
INSERT @Tenants (Id) SELECT Id FROM platform.Tenant;
REVERT;
ALTER ROLE dp_platform DROP MEMBER [dp_migration_audit_rewrite];
DROP USER [dp_migration_audit_rewrite];
COMMIT TRANSACTION;

DECLARE @Keys TABLE (Ordinal int NOT NULL PRIMARY KEY, Name nvarchar(32) NOT NULL);
INSERT @Keys (Ordinal, Name) VALUES (1, N'Email'), (2, N'DisplayName'), (3, N'IdentityProviderSubject');
DECLARE @Rows TABLE (Id uniqueidentifier NOT NULL PRIMARY KEY, Action nvarchar(32) NOT NULL, BeforePresent bit NOT NULL, AfterPresent bit NOT NULL,
                     BeforeNeeds bit NOT NULL, AfterNeeds bit NOT NULL, Marker nvarchar(16) NOT NULL);
DECLARE @Dealerships int = 0, @Email int = 0, @DisplayName int = 0, @Subject int = 0;
DECLARE @TenantId uniqueidentifier, @Key nvarchar(32), @Path nvarchar(64), @Ordinal int, @Last uniqueidentifier, @Changed int;

BEGIN TRY
    DECLARE tenants CURSOR LOCAL FAST_FORWARD FOR SELECT Id FROM @Tenants ORDER BY Id;
    OPEN tenants;
    FETCH NEXT FROM tenants INTO @TenantId;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        EXEC sys.sp_set_session_context @key = N'TenantId', @value = @TenantId;
        SET @Dealerships += 1;

        SET @Ordinal = 1;
        WHILE @Ordinal <= 3
        BEGIN
            SELECT @Key = Name FROM @Keys WHERE Ordinal = @Ordinal;
            SET @Path = N'$.' + @Key;
            SET @Last = NULL;
            WHILE 1 = 1
            BEGIN
                DELETE @Rows;
                INSERT @Rows (Id, Action, BeforePresent, AfterPresent, BeforeNeeds, AfterNeeds, Marker)
                SELECT TOP (1000) a.Id, a.Action,
                       IIF(b.[type] IS NULL, 0, 1), IIF(f.[type] IS NULL, 0, 1),
                       IIF(b.[type] <> 0 AND b.[value] NOT IN (N'<set>', N'<changed>', N'<cleared>'), 1, 0),
                       IIF(f.[type] <> 0 AND f.[value] NOT IN (N'<set>', N'<changed>', N'<cleared>'), 1, 0),
                       CASE WHEN b.[type] IS NULL OR b.[type] = 0 THEN N'<set>'
                            WHEN f.[type] IS NULL OR f.[type] = 0 THEN N'<cleared>'
                            ELSE N'<changed>' END
                FROM platform.AuditLog AS a
                OUTER APPLY (SELECT TOP (1) j.[type], j.[value] FROM OPENJSON(a.BeforeJson) AS j WHERE j.[key] = @Key) AS b
                OUTER APPLY (SELECT TOP (1) j.[type], j.[value] FROM OPENJSON(a.AfterJson) AS j WHERE j.[key] = @Key) AS f
                WHERE a.TenantId = @TenantId AND a.EntityType = N'User'
                  AND a.Action IN (N'Insert', N'Update', N'Delete', N'SoftDelete')
                  AND (@Last IS NULL OR a.Id > @Last)
                  AND ((a.Action IN (N'Delete', N'Update', N'SoftDelete') AND b.[type] <> 0 AND b.[value] NOT IN (N'<set>', N'<changed>', N'<cleared>'))
                       OR (a.Action IN (N'Insert', N'Update', N'SoftDelete') AND f.[type] <> 0 AND f.[value] NOT IN (N'<set>', N'<changed>', N'<cleared>')))
                ORDER BY a.Id;
                IF @@ROWCOUNT = 0
                    BREAK;
                SELECT TOP (1) @Last = Id FROM @Rows ORDER BY Id DESC;

                BEGIN TRANSACTION;
                UPDATE a
                SET a.BeforeJson = CASE
                        WHEN r.Action = N'Delete' AND r.BeforeNeeds = 1 THEN JSON_MODIFY(a.BeforeJson, @Path, N'<set>')
                        WHEN r.Action IN (N'Update', N'SoftDelete') AND r.BeforePresent = 1 THEN JSON_MODIFY(a.BeforeJson, @Path, r.Marker)
                        ELSE a.BeforeJson END,
                    a.AfterJson = CASE
                        WHEN r.Action = N'Insert' AND r.AfterNeeds = 1 THEN JSON_MODIFY(a.AfterJson, @Path, N'<set>')
                        WHEN r.Action IN (N'Update', N'SoftDelete') AND r.AfterPresent = 1 THEN JSON_MODIFY(a.AfterJson, @Path, r.Marker)
                        ELSE a.AfterJson END
                FROM platform.AuditLog AS a
                JOIN @Rows AS r ON r.Id = a.Id
                WHERE a.TenantId = @TenantId;
                SET @Changed = @@ROWCOUNT;
                COMMIT TRANSACTION;

                IF @Ordinal = 1 SET @Email += @Changed;
                ELSE IF @Ordinal = 2 SET @DisplayName += @Changed;
                ELSE SET @Subject += @Changed;
            END;
            SET @Ordinal += 1;
        END;

        FETCH NEXT FROM tenants INTO @TenantId;
    END;
    CLOSE tenants;
    DEALLOCATE tenants;
    EXEC sys.sp_set_session_context @key = N'TenantId', @value = NULL;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0
        ROLLBACK TRANSACTION;
    EXEC sys.sp_set_session_context @key = N'TenantId', @value = NULL;
    IF @XactAbortWasOn = 0
        SET XACT_ABORT OFF;
    THROW;
END CATCH;

IF @XactAbortWasOn = 0
    SET XACT_ABORT OFF;

PRINT FORMATMESSAGE(N'People audit rewrite: %d dealership(s) visited; change-log rows given markers: %d for Email, %d for DisplayName, %d for IdentityProviderSubject.',
    @Dealerships, @Email, @DisplayName, @Subject);
