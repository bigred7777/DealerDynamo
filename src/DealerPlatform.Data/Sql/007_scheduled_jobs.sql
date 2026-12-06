-- The tenant-aware job scheduler (Plan 3 Task 2; migration ScheduledJobs). Frozen: never edit, ship a new migration instead.
--
-- platform.ScheduledJob is a cross-tenant queue: one row per (TenantId, Kind, RefId), upserted by platform.usp_ScheduleJob.
-- Like Plan 1's routing tables it is outside RLS (security.RlsExclusion) and ProcOnly for dp_app, which reaches it only through
-- platform.usp_ScheduleJob / usp_CancelJob (security.ProcAccess); both take the tenant from SESSION_CONTEXT, never a parameter.
-- Not mapped in EF: the application never reads it.
--
-- dp_scheduler: the Workers' SchedulerHost login (ConnectionStrings:Scheduler). It holds EXECUTE on platform.usp_ClaimDueJobs,
-- usp_CompleteJob and usp_FailJob (granted in Repeatable/121) and nothing else: no table access, not a member of dp_app.
-- security.usp_ApplyGrants refuses a role membership (50027), an owned schema (50028) or any other permission (50073).
CREATE TABLE platform.ScheduledJob (
    Id          UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_ScheduledJob_Id DEFAULT NEWSEQUENTIALID(),
    TenantId    UNIQUEIDENTIFIER NOT NULL,
    Kind        NVARCHAR(64)     NOT NULL,
    RefId       UNIQUEIDENTIFIER NOT NULL,
    DueAt       DATETIME2(3)     NOT NULL,
    LeaseUntil  DATETIME2(3)     NULL,
    Attempts    INT              NOT NULL CONSTRAINT DF_ScheduledJob_Attempts DEFAULT 0,
    CompletedAt DATETIME2(3)     NULL,
    FailedAt    DATETIME2(3)     NULL,
    CreatedAt   DATETIME2(3)     NOT NULL CONSTRAINT DF_ScheduledJob_CreatedAt DEFAULT SYSUTCDATETIME(),
    CONSTRAINT PK_ScheduledJob PRIMARY KEY CLUSTERED (Id),
    CONSTRAINT UX_ScheduledJob_Tenant_Kind_Ref UNIQUE (TenantId, Kind, RefId),
    CONSTRAINT FK_ScheduledJob_Tenant FOREIGN KEY (TenantId) REFERENCES platform.Tenant (Id),
    CONSTRAINT CK_ScheduledJob_Kind CHECK (LEN(Kind) > 0),
    CONSTRAINT CK_ScheduledJob_Attempts CHECK (Attempts >= 0)
);

-- The claim scan: pending jobs only (completed and given-up rows leave the index).
CREATE INDEX IX_ScheduledJob_Due ON platform.ScheduledJob (DueAt) INCLUDE (LeaseUntil)
    WHERE CompletedAt IS NULL AND FailedAt IS NULL;

IF DATABASE_PRINCIPAL_ID(N'dp_scheduler') IS NULL
    CREATE ROLE dp_scheduler AUTHORIZATION dbo;

INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES
    (N'platform', N'ScheduledJob', N'ProcOnly');

INSERT security.RlsExclusion (SchemaName, TableName, Reason) VALUES
    (N'platform', N'ScheduledJob', N'Cross-tenant job queue; claimed by dp_scheduler through platform.usp_ClaimDueJobs, scheduled and cancelled by dp_app only through procedures that take the tenant from SESSION_CONTEXT.');

INSERT security.ProcAccess (SchemaName, ProcName) VALUES
    (N'platform', N'usp_ScheduleJob'),
    (N'platform', N'usp_CancelJob');
