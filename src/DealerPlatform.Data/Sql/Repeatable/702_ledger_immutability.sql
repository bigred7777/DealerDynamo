-- Posted entries are never changed or deleted, by any login (admin included): corrections are reversing entries.
-- dp_app is additionally denied every direct write (security.TableAccess ReadProcWrite).
CREATE OR ALTER TRIGGER accounting.trg_JournalEntry_NoChange ON accounting.JournalEntry
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    THROW 50010, N'accounting.JournalEntry is immutable: post a reversing entry instead of changing or deleting one.', 1;
END
GO
CREATE OR ALTER TRIGGER accounting.trg_JournalLine_NoChange ON accounting.JournalLine
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    THROW 50011, N'accounting.JournalLine is immutable: post a reversing entry instead of changing or deleting one.', 1;
END
