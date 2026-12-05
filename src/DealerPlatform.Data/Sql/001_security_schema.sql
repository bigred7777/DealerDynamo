-- security schema: RLS objects plus the manifests that drive policies and grants. Not mapped in EF.
IF SCHEMA_ID(N'security') IS NULL
    EXEC (N'CREATE SCHEMA security AUTHORIZATION dbo');
GO
-- Tables with a TenantId column that are deliberately outside RLS: pre-tenant routing tables only.
CREATE TABLE security.RlsExclusion (
    SchemaName sysname       NOT NULL,
    TableName  sysname       NOT NULL,
    Reason     nvarchar(500) NOT NULL,
    CONSTRAINT PK_RlsExclusion PRIMARY KEY (SchemaName, TableName)
);

-- One row per table: what dp_app may do with it. Enforced by security.usp_ApplyGrants. ReadProcWrite = SELECT plus an
-- explicit DENY on writes (written only by procedures, e.g. the ledger); ProcOnly denies SELECT too.
CREATE TABLE security.TableAccess (
    SchemaName sysname      NOT NULL,
    TableName  sysname      NOT NULL,
    AppAccess  nvarchar(20) NOT NULL,
    CONSTRAINT PK_TableAccess PRIMARY KEY (SchemaName, TableName),
    CONSTRAINT CK_TableAccess_AppAccess
        CHECK (AppAccess IN (N'ReadWriteDelete', N'ReadWrite', N'ReadInsert', N'ReadOnly', N'ReadProcWrite', N'ProcOnly', N'None'))
);

-- Procedures dp_app may execute (plus EXECUTE on the user-defined types their parameters use).
CREATE TABLE security.ProcAccess (
    SchemaName sysname NOT NULL,
    ProcName   sysname NOT NULL,
    CONSTRAINT PK_ProcAccess PRIMARY KEY (SchemaName, ProcName)
);

-- Column-level DENYs applied to dp_app after the table grants (e.g. parts.PartStock.OnHand UPDATE).
CREATE TABLE security.ColumnDeny (
    SchemaName sysname      NOT NULL,
    TableName  sysname      NOT NULL,
    ColumnName sysname      NOT NULL,
    Permission nvarchar(20) NOT NULL,
    CONSTRAINT PK_ColumnDeny PRIMARY KEY (SchemaName, TableName, ColumnName, Permission),
    CONSTRAINT CK_ColumnDeny_Permission CHECK (Permission IN (N'SELECT', N'UPDATE', N'REFERENCES'))
);

INSERT security.RlsExclusion (SchemaName, TableName, Reason) VALUES
    (N'platform',    N'IdentityRoute', N'Pre-tenant login routing; read only through platform.usp_ResolveIdentity.'),
    (N'integration', N'InboundRoute',  N'Pre-tenant inbound integration routing; read only through a usp_Resolve* procedure.'),
    (N'web',         N'HostnameRoute', N'Pre-tenant hostname routing; read only through a usp_Resolve* procedure.');
