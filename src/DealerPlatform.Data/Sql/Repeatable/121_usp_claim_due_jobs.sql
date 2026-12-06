-- The worker side of the job scheduler (platform.ScheduledJob, frozen 007): EXECUTE for dp_scheduler only (the Workers'
-- SchedulerHost login), never listed in security.ProcAccess, so dp_app (and dp_platform, its member) cannot claim, settle or release.
-- Ownership chaining lets these procedures touch the table, on which dp_scheduler itself holds nothing. Time is SQL time
-- (SYSUTCDATETIME), except a retry's due time, which the host computes.
-- Errors: 50072 invalid argument (@Batch outside 1-1000, @LeaseSeconds outside 1-3600, a required parameter NULL).
--
-- Claim token (ruling R12): (Attempts, LeaseUntil), both returned by usp_ClaimDueJobs. usp_CompleteJob, usp_FailJob and
-- usp_ReleaseJob change the row only while it is pending and still carries that exact token. Attempts alone is not enough:
-- usp_ScheduleJob resets it to 0, so a run started before a reschedule and the claim after it would both be attempt 1. A new
-- claim always writes a new LeaseUntil (SQL time, ms precision), so an old run's token no longer matches after a re-claim, a
-- reschedule (LeaseUntil cleared) or a cancel (row gone).
--
-- Claims up to @Batch due jobs: pending (not completed, not given up), DueAt <= now, lease NULL or expired, fewer than 10 attempts.
-- Each claim sets LeaseUntil = now + @LeaseSeconds and increments Attempts; DueAt is returned too (the host caps transient releases by
-- how long the job has been due, Task 16 fix round 2). UPDLOCK + READPAST: concurrent claimers skip each
-- other's locked rows instead of waiting, and never claim the same row twice. A job whose worker dies is claimed again once its
-- lease expires (handlers are idempotent), at most 10 claims in all.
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
        SELECT TOP (@Batch) Id, TenantId, Kind, RefId, LeaseUntil, Attempts, DueAt
        FROM platform.ScheduledJob WITH (UPDLOCK, READPAST, ROWLOCK)
        WHERE CompletedAt IS NULL AND FailedAt IS NULL
          AND DueAt <= @Now
          AND (LeaseUntil IS NULL OR LeaseUntil <= @Now)
          AND Attempts < 10
        ORDER BY DueAt
    )
    UPDATE Due
    SET LeaseUntil = DATEADD(SECOND, @LeaseSeconds, @Now), Attempts = Attempts + 1
    OUTPUT inserted.Id, inserted.TenantId, inserted.Kind, inserted.RefId, inserted.Attempts, inserted.LeaseUntil, inserted.DueAt;
END
GO
GRANT EXECUTE ON OBJECT::platform.usp_ClaimDueJobs TO dp_scheduler;
GO
-- Marks a claimed job done, if the claim token still matches (see the header). Returns the number of rows changed (0 or 1).
CREATE OR ALTER PROCEDURE platform.usp_CompleteJob
    @Id         UNIQUEIDENTIFIER,
    @Attempts   INT,
    @LeaseUntil DATETIME2(3)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @Id IS NULL OR @Attempts IS NULL OR @LeaseUntil IS NULL
        THROW 50072, N'platform.usp_CompleteJob: @Id, @Attempts and @LeaseUntil are required.', 1;

    UPDATE platform.ScheduledJob
    SET CompletedAt = SYSUTCDATETIME(), LeaseUntil = NULL
    WHERE Id = @Id AND Attempts = @Attempts AND LeaseUntil = @LeaseUntil AND CompletedAt IS NULL AND FailedAt IS NULL;

    SELECT @@ROWCOUNT AS Changed;
END
GO
GRANT EXECUTE ON OBJECT::platform.usp_CompleteJob TO dp_scheduler;
GO
-- Records a failed attempt of the claim (same token check). The job is due again at @RetryAt (the host's backoff), unless this was
-- its 10th attempt, when FailedAt is set and it is never claimed again. Every failure goes through the same backoff, a kind with no
-- handler included (ruling R10), so there is no "give up now" path: @RetryAt is required. Returns FailedAt (NULL while it will be
-- retried); no row when the token no longer matches.
CREATE OR ALTER PROCEDURE platform.usp_FailJob
    @Id         UNIQUEIDENTIFIER,
    @Attempts   INT,
    @LeaseUntil DATETIME2(3),
    @RetryAt    DATETIME2(3)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @Id IS NULL OR @Attempts IS NULL OR @LeaseUntil IS NULL OR @RetryAt IS NULL
        THROW 50072, N'platform.usp_FailJob: @Id, @Attempts, @LeaseUntil and @RetryAt are required.', 1;

    UPDATE platform.ScheduledJob
    SET LeaseUntil = NULL,
        DueAt = IIF(Attempts >= 10, DueAt, @RetryAt),
        FailedAt = IIF(Attempts >= 10, SYSUTCDATETIME(), NULL)
    OUTPUT inserted.FailedAt
    WHERE Id = @Id AND Attempts = @Attempts AND LeaseUntil = @LeaseUntil AND CompletedAt IS NULL AND FailedAt IS NULL;
END
GO
GRANT EXECUTE ON OBJECT::platform.usp_FailJob TO dp_scheduler;
GO
-- Gives a claimed job back unrun (same token check): its lease is cleared and the claim's attempt is not counted, so any worker
-- can claim it at once. The host releases a job when too little of its batch's lease is left to start it safely. Returns the
-- number of rows changed (0 or 1).
CREATE OR ALTER PROCEDURE platform.usp_ReleaseJob
    @Id         UNIQUEIDENTIFIER,
    @Attempts   INT,
    @LeaseUntil DATETIME2(3)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @Id IS NULL OR @Attempts IS NULL OR @LeaseUntil IS NULL
        THROW 50072, N'platform.usp_ReleaseJob: @Id, @Attempts and @LeaseUntil are required.', 1;

    UPDATE platform.ScheduledJob
    SET LeaseUntil = NULL, Attempts = Attempts - 1
    WHERE Id = @Id AND Attempts = @Attempts AND LeaseUntil = @LeaseUntil AND Attempts > 0
      AND CompletedAt IS NULL AND FailedAt IS NULL;

    SELECT @@ROWCOUNT AS Changed;
END
GO
GRANT EXECUTE ON OBJECT::platform.usp_ReleaseJob TO dp_scheduler;
