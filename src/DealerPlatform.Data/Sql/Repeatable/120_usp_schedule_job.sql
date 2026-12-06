-- The app side of the job scheduler (platform.ScheduledJob, frozen 007): dp_app may EXECUTE both procedures (security.ProcAccess,
-- granted by usp_ApplyGrants). Both act only inside the tenant in SESSION_CONTEXT; neither takes a tenant parameter. They run on the
-- caller's connection and transaction (IJobScheduler), so a schedule commits or rolls back with the business change.
-- Errors: 50070 no TenantId in SESSION_CONTEXT; 50071 invalid argument (Kind empty or longer than 64, RefId or DueAt NULL).
-- Upsert: one row per (TenantId, Kind, RefId). Scheduling again replaces DueAt, clears CompletedAt, FailedAt and LeaseUntil and resets
-- Attempts, so a completed or given-up job runs again and a running one is released: LeaseUntil is cleared, so its worker's claim
-- token (Attempts, LeaseUntil; ruling R12) no longer matches and its usp_CompleteJob/usp_FailJob change nothing.
CREATE OR ALTER PROCEDURE platform.usp_ScheduleJob
    @Kind  NVARCHAR(4000),
    @RefId UNIQUEIDENTIFIER,
    @DueAt DATETIME2(3)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    IF @TenantId IS NULL
        THROW 50070, N'platform.usp_ScheduleJob: no TenantId in SESSION_CONTEXT.', 1;
    IF @Kind IS NULL OR LEN(@Kind) = 0 OR LEN(@Kind) > 64 OR DATALENGTH(@Kind) > 128
        THROW 50071, N'platform.usp_ScheduleJob: @Kind must be 1-64 characters.', 1;
    IF @RefId IS NULL OR @DueAt IS NULL
        THROW 50071, N'platform.usp_ScheduleJob: @RefId and @DueAt are required.', 1;

    BEGIN TRANSACTION;

    -- UPDLOCK + HOLDLOCK (key-range lock on the unique index) so two concurrent schedules of one key cannot both insert.
    UPDATE platform.ScheduledJob WITH (UPDLOCK, HOLDLOCK)
    SET DueAt = @DueAt, LeaseUntil = NULL, Attempts = 0, CompletedAt = NULL, FailedAt = NULL
    WHERE TenantId = @TenantId AND Kind = @Kind AND RefId = @RefId;

    IF @@ROWCOUNT = 0
        INSERT platform.ScheduledJob (TenantId, Kind, RefId, DueAt)
        VALUES (@TenantId, @Kind, @RefId, @DueAt);

    COMMIT TRANSACTION;
END
GO
-- Removes the job (whatever its state). A worker running it at that moment finds no row to complete or fail. Cancelling a job that
-- does not exist is not an error.
CREATE OR ALTER PROCEDURE platform.usp_CancelJob
    @Kind  NVARCHAR(4000),
    @RefId UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    IF @TenantId IS NULL
        THROW 50070, N'platform.usp_CancelJob: no TenantId in SESSION_CONTEXT.', 1;
    IF @Kind IS NULL OR LEN(@Kind) = 0 OR LEN(@Kind) > 64 OR DATALENGTH(@Kind) > 128 OR @RefId IS NULL
        THROW 50071, N'platform.usp_CancelJob: @Kind must be 1-64 characters and @RefId is required.', 1;

    DELETE platform.ScheduledJob
    WHERE TenantId = @TenantId AND Kind = @Kind AND RefId = @RefId;
END
