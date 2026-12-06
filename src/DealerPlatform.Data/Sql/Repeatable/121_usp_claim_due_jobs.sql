-- The worker side of the job scheduler (platform.ScheduledJob, frozen 007): EXECUTE for dp_scheduler only (the Workers'
-- SchedulerHost login), never listed in security.ProcAccess, so dp_app (and dp_platform, its member) cannot claim, complete or fail.
-- Ownership chaining lets these procedures touch the table, on which dp_scheduler itself holds nothing. Time is SQL time
-- (SYSUTCDATETIME), except a retry's due time, which the host computes.
-- Errors: 50072 invalid argument (@Batch outside 1-1000, @LeaseSeconds outside 1-3600, @Id or @Attempts NULL).
--
-- Claims up to @Batch due jobs: pending (not completed, not given up), DueAt <= now, lease NULL or expired. Each claim sets
-- LeaseUntil = now + @LeaseSeconds and increments Attempts; the row's Attempts is the claim's token for usp_CompleteJob/usp_FailJob.
-- UPDLOCK + READPAST: concurrent claimers skip each other's locked rows instead of waiting, and never claim the same row twice.
-- A job whose worker dies is claimed again once its lease expires (handlers are idempotent), at most 10 claims in all.
CREATE OR ALTER PROCEDURE platform.usp_ClaimDueJobs
    @Batch        INT,
    @LeaseSeconds INT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @Batch IS NULL OR @Batch < 1 OR @Batch > 1000
        THROW 50072, N'platform.usp_ClaimDueJobs: @Batch must be 1-1000.', 1;
    IF @LeaseSeconds IS NULL OR @LeaseSeconds < 1 OR @LeaseSeconds > 3600
        THROW 50072, N'platform.usp_ClaimDueJobs: @LeaseSeconds must be 1-3600.', 1;

    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();

    -- A job whose 10th claim expired without being completed or failed (its worker died every time, e.g. the handler crashes the
    -- process) is given up rather than claimed an 11th time, so it also leaves the filtered index.
    UPDATE platform.ScheduledJob WITH (UPDLOCK, READPAST, ROWLOCK)
    SET FailedAt = @Now, LeaseUntil = NULL
    WHERE CompletedAt IS NULL AND FailedAt IS NULL
      AND DueAt <= @Now AND LeaseUntil <= @Now AND Attempts >= 10;

    -- Served by the filtered index IX_ScheduledJob_Due (pending rows only).
    WITH Due AS (
        SELECT TOP (@Batch) Id, TenantId, Kind, RefId, LeaseUntil, Attempts
        FROM platform.ScheduledJob WITH (UPDLOCK, READPAST, ROWLOCK)
        WHERE CompletedAt IS NULL AND FailedAt IS NULL
          AND DueAt <= @Now
          AND (LeaseUntil IS NULL OR LeaseUntil <= @Now)
          AND Attempts < 10
        ORDER BY DueAt
    )
    UPDATE Due
    SET LeaseUntil = DATEADD(SECOND, @LeaseSeconds, @Now), Attempts = Attempts + 1
    OUTPUT inserted.Id, inserted.TenantId, inserted.Kind, inserted.RefId, inserted.Attempts;
END
GO
GRANT EXECUTE ON OBJECT::platform.usp_ClaimDueJobs TO dp_scheduler;
GO
-- Marks a claimed job done. Only the current claim may: @Attempts must equal the row's Attempts and the row must still be leased and
-- pending, so a worker whose lease expired (and was re-claimed), or whose job was rescheduled or cancelled meanwhile, changes nothing.
-- Returns the number of rows changed (0 or 1).
CREATE OR ALTER PROCEDURE platform.usp_CompleteJob
    @Id       UNIQUEIDENTIFIER,
    @Attempts INT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @Id IS NULL OR @Attempts IS NULL
        THROW 50072, N'platform.usp_CompleteJob: @Id and @Attempts are required.', 1;

    UPDATE platform.ScheduledJob
    SET CompletedAt = SYSUTCDATETIME(), LeaseUntil = NULL
    WHERE Id = @Id AND Attempts = @Attempts AND LeaseUntil IS NOT NULL AND CompletedAt IS NULL AND FailedAt IS NULL;

    SELECT @@ROWCOUNT AS Changed;
END
GO
GRANT EXECUTE ON OBJECT::platform.usp_CompleteJob TO dp_scheduler;
GO
-- Records a failed attempt of the current claim (same guard as usp_CompleteJob). The job is due again at @RetryAt, unless it has
-- used its 10th attempt or @RetryAt is NULL (no retry: e.g. no handler for its Kind), when FailedAt is set and it is never claimed
-- again. Returns FailedAt (NULL while it will be retried); no row when the claim no longer matches.
CREATE OR ALTER PROCEDURE platform.usp_FailJob
    @Id       UNIQUEIDENTIFIER,
    @Attempts INT,
    @RetryAt  DATETIME2(3)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @Id IS NULL OR @Attempts IS NULL
        THROW 50072, N'platform.usp_FailJob: @Id and @Attempts are required.', 1;

    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();

    UPDATE platform.ScheduledJob
    SET LeaseUntil = NULL,
        DueAt = IIF(@RetryAt IS NULL OR Attempts >= 10, DueAt, @RetryAt),
        FailedAt = IIF(@RetryAt IS NULL OR Attempts >= 10, @Now, NULL)
    OUTPUT inserted.FailedAt
    WHERE Id = @Id AND Attempts = @Attempts AND LeaseUntil IS NOT NULL AND CompletedAt IS NULL AND FailedAt IS NULL;
END
GO
GRANT EXECUTE ON OBJECT::platform.usp_FailJob TO dp_scheduler;
