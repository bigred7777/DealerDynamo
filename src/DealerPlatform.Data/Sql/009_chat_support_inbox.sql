-- The staff support inbox (chat plan Task 1; migration ChatThreads). Frozen: never edit, ship a new migration instead.
--
-- chat.SupportInbox holds one row per dealership with a support conversation: when its last message was sent and, while the
-- dealership's newest support message has no staff reply, since when it has been waiting. Staff list every dealership's row at once,
-- so like platform.ScheduledJob (frozen 007) it is outside RLS (security.RlsExclusion) and ProcOnly for dp_app. dp_app writes it only
-- through chat.usp_TouchSupportInbox (security.ProcAccess), which takes the tenant from SESSION_CONTEXT, never a parameter; staff read
-- it only through chat.usp_ListSupportInbox (EXECUTE for dp_platform only, Repeatable/830). Both reach the table by ownership chaining.
-- Not mapped in EF. Holds no message text.
CREATE TABLE chat.SupportInbox (
    TenantId      UNIQUEIDENTIFIER NOT NULL,
    LastMessageAt DATETIME2(3)     NOT NULL,
    WaitingSince  DATETIME2(3)     NULL,
    CONSTRAINT PK_SupportInbox PRIMARY KEY CLUSTERED (TenantId),
    CONSTRAINT FK_SupportInbox_Tenant FOREIGN KEY (TenantId) REFERENCES platform.Tenant (Id)
);

INSERT security.TableAccess (SchemaName, TableName, AppAccess) VALUES
    (N'chat', N'SupportInbox', N'ProcOnly');

INSERT security.RlsExclusion (SchemaName, TableName, Reason) VALUES
    (N'chat', N'SupportInbox', N'Cross-tenant staff support inbox; listed by dp_platform only through chat.usp_ListSupportInbox, written by dp_app only through chat.usp_TouchSupportInbox, which takes the tenant from SESSION_CONTEXT.');

INSERT security.ProcAccess (SchemaName, ProcName) VALUES
    (N'chat', N'usp_TouchSupportInbox');
