-- Lines passed to accounting.usp_PostJournalEntry. Table types cannot be altered, so this creates it once; dp_app gets
-- EXECUTE on it automatically from security.usp_ApplyGrants because a ProcAccess procedure takes it as a parameter.
IF TYPE_ID(N'accounting.JournalLineInput') IS NULL
    CREATE TYPE accounting.JournalLineInput AS TABLE (
        [LineNo]      INT              NOT NULL PRIMARY KEY,
        AccountId     UNIQUEIDENTIFIER NOT NULL,
        Debit         DECIMAL(19,2)    NOT NULL,
        Credit        DECIMAL(19,2)    NOT NULL,
        ControlNumber NVARCHAR(40)     NULL,
        DepartmentId  UNIQUEIDENTIFIER NULL,
        RooftopId     UNIQUEIDENTIFIER NULL,
        Memo          NVARCHAR(500)    NULL);
