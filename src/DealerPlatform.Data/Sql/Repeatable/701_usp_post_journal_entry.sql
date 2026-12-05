-- The only way to write the general ledger (dp_app may read JournalEntry, JournalLine, AccountBalance but is denied writes;
-- this procedure reaches them by ownership chaining, and RLS still applies because it filters on SESSION_CONTEXT).
--
-- Transactions: runs inside the CALLER's transaction (business write + posting commit or fail together). It opens none,
-- never rolls back, and raises with THROW only; with XACT_ABORT ON any error rolls the caller's transaction back and aborts
-- the batch, so the caller sees the original error (no 266) and its own rollback completes as a no-op.
--
-- Errors: 50001 unbalanced / fewer than 2 lines / a line that is not exactly one positive debit or credit;
-- 50002 no single period covers @PostingDate, or it is not Open; 50003 company, account, department, rooftop, source or
-- reversed entry not in this tenant's accounting company; 50004 control-account line without a control number;
-- 50005 entry already reversed; 50006 no journal number sequence; 50007 reversal lines do not mirror the original;
-- 50012 reversal dated before the original; 50013 source revision out of sequence; 50008 no tenant in SESSION_CONTEXT;
-- 50009 no transaction. A duplicate source document revision fails on UX_JournalEntry_SourceDocument (2601), mapped by the
-- C# wrapper.
--
-- Source revisions (ruling R15): a source document's original postings are revisions 1, 2, 3 ... Revision n may be posted only
-- when it is exactly one more than the highest posted revision and every lower revision has been reversed (deal unwound and
-- rebooked, RO reopened and reclosed). A revision that already exists (a retry) is left to the unique index, so it surfaces as
-- a duplicate. @SourceRevision is ignored for a reversal, which records the revision of the entry it reverses.
--
-- Locking: the covering FiscalPeriod row is read WITH (UPDLOCK, HOLDLOCK) before anything else, so a period close (an
-- UPDATE of that row) waits for in-flight postings and a posting waits for an in-flight close, then sees its status.
-- Postings into one company's period therefore serialize on that row; the number sequence row (X lock until commit)
-- serializes the rest, and balances are updated one key at a time in ascending (AccountId, DepartmentId) order.
CREATE OR ALTER PROCEDURE accounting.usp_PostJournalEntry
    @AccountingCompanyId UNIQUEIDENTIFIER,
    @SourceId            UNIQUEIDENTIFIER,
    @SourceDocumentType  NVARCHAR(40),
    @SourceDocumentId    UNIQUEIDENTIFIER,
    @PostingDate         DATE,
    @Description         NVARCHAR(500),
    @Lines               accounting.JournalLineInput READONLY,
    @ReversesEntryId     UNIQUEIDENTIFIER = NULL,
    @SourceRevision      SMALLINT = 1,
    @EntryId             UNIQUEIDENTIFIER OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @@TRANCOUNT = 0
        THROW 50009, N'accounting.usp_PostJournalEntry must be called inside a transaction.', 1;

    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    DECLARE @UserId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'UserId'));
    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @NoDepartment UNIQUEIDENTIFIER = '00000000-0000-0000-0000-000000000000';
    DECLARE @msg NVARCHAR(2048);

    IF @TenantId IS NULL
        THROW 50008, N'accounting.usp_PostJournalEntry: no TenantId in SESSION_CONTEXT.', 1;

    ---------------------------------------------------------------------------------------------------------------
    -- Validation. Nothing is written until every check has passed.
    ---------------------------------------------------------------------------------------------------------------
    DECLARE @LineCount INT, @Debits DECIMAL(38,2), @Credits DECIMAL(38,2), @BadLines INT;
    SELECT @LineCount = COUNT(*),
           @Debits = ISNULL(SUM(Debit), 0),
           @Credits = ISNULL(SUM(Credit), 0),
           @BadLines = ISNULL(SUM(CASE WHEN (Debit > 0 AND Credit = 0) OR (Credit > 0 AND Debit = 0) THEN 0 ELSE 1 END), 0)
    FROM @Lines;
    IF @LineCount < 2 OR @BadLines > 0 OR @Debits <> @Credits
    BEGIN
        SET @msg = CONCAT(N'Journal entry is not balanced: ', @LineCount, N' line(s), debits ', @Debits, N', credits ', @Credits,
                          N', ', @BadLines, N' line(s) that are not exactly one positive debit or credit.');
        THROW 50001, @msg, 1;
    END;

    IF NOT EXISTS (SELECT 1 FROM accounting.AccountingCompany WHERE TenantId = @TenantId AND Id = @AccountingCompanyId)
        THROW 50003, N'Accounting company not found in this tenant.', 1;

    DECLARE @PeriodId UNIQUEIDENTIFIER, @PeriodStatus NVARCHAR(32), @Periods INT;
    SELECT @PeriodId = p.Id, @PeriodStatus = p.Status
    FROM accounting.FiscalPeriod p WITH (UPDLOCK, HOLDLOCK)
    WHERE p.TenantId = @TenantId AND p.AccountingCompanyId = @AccountingCompanyId
      AND p.StartDate <= @PostingDate AND p.EndDate >= @PostingDate;
    SET @Periods = @@ROWCOUNT;
    IF @Periods <> 1 OR @PeriodStatus <> N'Open'
    BEGIN
        SET @msg = CASE WHEN @Periods = 0 THEN CONCAT(N'No fiscal period covers ', @PostingDate, N'.')
                        WHEN @Periods > 1 THEN CONCAT(N'More than one fiscal period covers ', @PostingDate, N'.')
                        ELSE CONCAT(N'The fiscal period covering ', @PostingDate, N' is ', @PeriodStatus, N', not Open.') END;
        THROW 50002, @msg, 1;
    END;

    IF EXISTS (SELECT 1 FROM @Lines l
               WHERE NOT EXISTS (SELECT 1 FROM accounting.Account a
                                 WHERE a.TenantId = @TenantId AND a.AccountingCompanyId = @AccountingCompanyId AND a.Id = l.AccountId))
        THROW 50003, N'A line names an account that is not in this accounting company.', 1;

    IF EXISTS (SELECT 1 FROM @Lines l
               WHERE l.DepartmentId IS NOT NULL
                 AND NOT EXISTS (SELECT 1 FROM platform.Department d
                                 JOIN platform.Rooftop r ON r.TenantId = d.TenantId AND r.Id = d.RooftopId
                                 WHERE d.TenantId = @TenantId AND d.Id = l.DepartmentId AND r.AccountingCompanyId = @AccountingCompanyId))
        THROW 50003, N'A line names a department whose rooftop does not post to this accounting company.', 1;

    IF EXISTS (SELECT 1 FROM @Lines l
               WHERE l.RooftopId IS NOT NULL
                 AND NOT EXISTS (SELECT 1 FROM platform.Rooftop r
                                 WHERE r.TenantId = @TenantId AND r.Id = l.RooftopId AND r.AccountingCompanyId = @AccountingCompanyId))
        THROW 50003, N'A line names a rooftop that does not post to this accounting company.', 1;

    IF NOT EXISTS (SELECT 1 FROM accounting.JournalSource WHERE TenantId = @TenantId AND Id = @SourceId)
        THROW 50003, N'Journal source not found in this tenant.', 1;

    IF @ReversesEntryId IS NOT NULL
       AND NOT EXISTS (SELECT 1 FROM accounting.JournalEntry
                       WHERE TenantId = @TenantId AND AccountingCompanyId = @AccountingCompanyId AND Id = @ReversesEntryId)
        THROW 50003, N'The entry to reverse is not in this accounting company.', 1;

    IF EXISTS (SELECT 1 FROM @Lines l
               JOIN accounting.Account a ON a.TenantId = @TenantId AND a.Id = l.AccountId
               WHERE a.ControlType <> N'None' AND NULLIF(LTRIM(RTRIM(l.ControlNumber)), N'') IS NULL)
        THROW 50004, N'A line on a control account has no control number.', 1;

    -- UPDLOCK/HOLDLOCK: a concurrent reversal of the same entry (possibly in another period) waits here and then sees this one.
    IF @ReversesEntryId IS NOT NULL
       AND EXISTS (SELECT 1 FROM accounting.JournalEntry WITH (UPDLOCK, HOLDLOCK)
                   WHERE TenantId = @TenantId AND AccountingCompanyId = @AccountingCompanyId AND ReversesEntryId = @ReversesEntryId)
        THROW 50005, N'The entry has already been reversed.', 1;

    -- A reversal must undo the original exactly (only one reversal per entry is allowed, so a wrong one could never be
    -- corrected): not dated before it, and its lines, aggregated per (account, department, rooftop, control number), must
    -- equal the original's with debits and credits swapped. Compared as sets both ways.
    IF @ReversesEntryId IS NOT NULL
    BEGIN
        IF EXISTS (SELECT 1 FROM accounting.JournalEntry
                   WHERE TenantId = @TenantId AND AccountingCompanyId = @AccountingCompanyId AND Id = @ReversesEntryId
                     AND PostingDate > @PostingDate)
            THROW 50012, N'A reversal cannot be dated before the entry it reverses.', 1;

        DECLARE @Original TABLE (AccountId UNIQUEIDENTIFIER, DepartmentId UNIQUEIDENTIFIER, RooftopId UNIQUEIDENTIFIER,
                                 ControlNumber NVARCHAR(40), Debit DECIMAL(38,2), Credit DECIMAL(38,2));
        DECLARE @Reversal TABLE (AccountId UNIQUEIDENTIFIER, DepartmentId UNIQUEIDENTIFIER, RooftopId UNIQUEIDENTIFIER,
                                 ControlNumber NVARCHAR(40), Debit DECIMAL(38,2), Credit DECIMAL(38,2));
        -- The original's debits become the reversal's credits.
        INSERT @Original
        SELECT AccountId, DepartmentId, RooftopId, ControlNumber, SUM(Credit), SUM(Debit)
        FROM accounting.JournalLine
        WHERE TenantId = @TenantId AND AccountingCompanyId = @AccountingCompanyId AND EntryId = @ReversesEntryId
        GROUP BY AccountId, DepartmentId, RooftopId, ControlNumber;
        INSERT @Reversal
        SELECT AccountId, DepartmentId, RooftopId, NULLIF(LTRIM(RTRIM(ControlNumber)), N''), SUM(Debit), SUM(Credit)
        FROM @Lines
        GROUP BY AccountId, DepartmentId, RooftopId, NULLIF(LTRIM(RTRIM(ControlNumber)), N'');

        IF EXISTS (SELECT * FROM @Original EXCEPT SELECT * FROM @Reversal)
           OR EXISTS (SELECT * FROM @Reversal EXCEPT SELECT * FROM @Original)
            THROW 50007, N'A reversal must mirror the original entry exactly: same accounts, departments, rooftops, control numbers and amounts, with debits and credits swapped.', 1;
    END;

    IF @ReversesEntryId IS NOT NULL
        SELECT @SourceRevision = SourceRevision
        FROM accounting.JournalEntry
        WHERE TenantId = @TenantId AND AccountingCompanyId = @AccountingCompanyId AND Id = @ReversesEntryId;
    ELSE IF @SourceRevision IS NULL OR @SourceRevision < 1 OR (@SourceDocumentId IS NULL AND @SourceRevision <> 1)
    BEGIN
        SET @msg = CONCAT(N'Source revision ', ISNULL(CAST(@SourceRevision AS NVARCHAR(10)), N'NULL'),
                          N' is not valid: revisions start at 1, and an entry without a source document is always revision 1.');
        THROW 50013, @msg, 1;
    END
    ELSE IF @SourceDocumentId IS NOT NULL
    BEGIN
        DECLARE @MaxRevision SMALLINT = ISNULL(
            (SELECT MAX(SourceRevision) FROM accounting.JournalEntry
             WHERE TenantId = @TenantId AND AccountingCompanyId = @AccountingCompanyId AND SourceDocumentType = @SourceDocumentType
               AND SourceDocumentId = @SourceDocumentId AND ReversesEntryId IS NULL), 0);
        IF @SourceRevision > @MaxRevision + 1
        BEGIN
            SET @msg = CONCAT(N'Source revision ', @SourceRevision, N' skips a revision: the highest posted revision of this source document is ',
                              @MaxRevision, N', so the next must be ', @MaxRevision + 1, N'.');
            THROW 50013, @msg, 1;
        END;
        -- (@SourceRevision <= @MaxRevision is a retry of a posted revision: UX_JournalEntry_SourceDocument rejects it.)
        IF @SourceRevision = @MaxRevision + 1
           AND EXISTS (SELECT 1 FROM accounting.JournalEntry o
                       WHERE o.TenantId = @TenantId AND o.AccountingCompanyId = @AccountingCompanyId
                         AND o.SourceDocumentType = @SourceDocumentType AND o.SourceDocumentId = @SourceDocumentId
                         AND o.ReversesEntryId IS NULL AND o.SourceRevision < @SourceRevision
                         AND NOT EXISTS (SELECT 1 FROM accounting.JournalEntry r
                                         WHERE r.TenantId = @TenantId AND r.AccountingCompanyId = @AccountingCompanyId
                                           AND r.ReversesEntryId = o.Id))
        BEGIN
            SET @msg = CONCAT(N'Source revision ', @SourceRevision, N' cannot be posted while an earlier revision of this source document is not reversed.');
            THROW 50013, @msg, 1;
        END;
    END;

    ---------------------------------------------------------------------------------------------------------------
    -- Writes.
    ---------------------------------------------------------------------------------------------------------------
    -- NextValue is the next number to hand out: take it and advance the row in one statement.
    DECLARE @Number TABLE (Value BIGINT NOT NULL);
    UPDATE platform.NumberSequence
    SET NextValue = NextValue + 1, UpdatedAt = @Now, UpdatedBy = @UserId
    OUTPUT deleted.NextValue INTO @Number (Value)
    WHERE TenantId = @TenantId AND ScopeType = N'AccountingCompany' AND ScopeId = @AccountingCompanyId AND Kind = N'JournalEntry';
    IF @@ROWCOUNT = 0
        THROW 50006, N'No JournalEntry number sequence for this accounting company.', 1;

    -- Sequential ids, like EF's generator, keep inserts at the end of the (TenantId, Id) clustered index.
    DECLARE @EntryIds TABLE (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWSEQUENTIALID(), Dummy BIT NOT NULL);
    INSERT @EntryIds (Dummy) VALUES (0);
    SELECT @EntryId = Id FROM @EntryIds;

    INSERT accounting.JournalEntry
        (Id, TenantId, AccountingCompanyId, Number, SourceId, SourceDocumentType, SourceDocumentId, SourceRevision, PostingDate,
         PeriodId, Description, ReversesEntryId, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    SELECT @EntryId, @TenantId, @AccountingCompanyId, n.Value, @SourceId, @SourceDocumentType, @SourceDocumentId, @SourceRevision,
           @PostingDate, @PeriodId, @Description, @ReversesEntryId, @Now, @Now, @UserId, @UserId
    FROM @Number n;

    DECLARE @LineIds TABLE ([LineNo] INT NOT NULL PRIMARY KEY, Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWSEQUENTIALID());
    INSERT @LineIds ([LineNo]) SELECT [LineNo] FROM @Lines ORDER BY [LineNo];

    INSERT accounting.JournalLine
        (Id, TenantId, AccountingCompanyId, EntryId, [LineNo], AccountId, Debit, Credit, ControlNumber, DepartmentId, RooftopId,
         Memo, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    SELECT i.Id, @TenantId, @AccountingCompanyId, @EntryId, l.[LineNo], l.AccountId, l.Debit, l.Credit,
           NULLIF(LTRIM(RTRIM(l.ControlNumber)), N''), l.DepartmentId, l.RooftopId, l.Memo, @Now, @Now, @UserId, @UserId
    FROM @Lines l
    JOIN @LineIds i ON i.[LineNo] = l.[LineNo];

    -- Balances: one key at a time in ascending order, update-then-insert under UPDLOCK/HOLDLOCK (no duplicate-key races,
    -- and every posting takes balance locks in the same order).
    DECLARE @Totals TABLE (
        AccountId UNIQUEIDENTIFIER NOT NULL, DepartmentId UNIQUEIDENTIFIER NOT NULL,
        Debit DECIMAL(19,2) NOT NULL, Credit DECIMAL(19,2) NOT NULL,
        PRIMARY KEY (AccountId, DepartmentId));
    INSERT @Totals (AccountId, DepartmentId, Debit, Credit)
    SELECT AccountId, ISNULL(DepartmentId, @NoDepartment), SUM(Debit), SUM(Credit)
    FROM @Lines
    GROUP BY AccountId, ISNULL(DepartmentId, @NoDepartment);

    DECLARE @AccountId UNIQUEIDENTIFIER, @DepartmentId UNIQUEIDENTIFIER, @Debit DECIMAL(19,2), @Credit DECIMAL(19,2);
    DECLARE balances CURSOR LOCAL FAST_FORWARD FOR
        SELECT AccountId, DepartmentId, Debit, Credit FROM @Totals ORDER BY AccountId, DepartmentId;
    OPEN balances;
    FETCH NEXT FROM balances INTO @AccountId, @DepartmentId, @Debit, @Credit;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        UPDATE accounting.AccountBalance WITH (UPDLOCK, HOLDLOCK)
        SET DebitTotal = DebitTotal + @Debit, CreditTotal = CreditTotal + @Credit, UpdatedAt = @Now, UpdatedBy = @UserId
        WHERE TenantId = @TenantId AND AccountId = @AccountId AND PeriodId = @PeriodId AND DepartmentId = @DepartmentId;

        IF @@ROWCOUNT = 0
            INSERT accounting.AccountBalance
                (Id, TenantId, AccountingCompanyId, AccountId, PeriodId, DepartmentId, DebitTotal, CreditTotal,
                 CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
            VALUES (NEWID(), @TenantId, @AccountingCompanyId, @AccountId, @PeriodId, @DepartmentId, @Debit, @Credit,
                    @Now, @Now, @UserId, @UserId);

        FETCH NEXT FROM balances INTO @AccountId, @DepartmentId, @Debit, @Credit;
    END;
    CLOSE balances;
    DEALLOCATE balances;
END
