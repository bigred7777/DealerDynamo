-- parts.PartTransaction is the perpetual-inventory ledger. Apply keeps PartStock.OnHand in step (the app login cannot
-- update OnHand itself: security.ColumnDeny), NoChange makes the ledger append-only for every login.
CREATE OR ALTER TRIGGER parts.trg_PartTransaction_Apply ON parts.PartTransaction
AFTER INSERT
AS
BEGIN
    SET NOCOUNT ON;

    -- One row per part, however many ledger rows the statement inserted for it.
    DECLARE @Delta TABLE (
        TenantId UNIQUEIDENTIFIER NOT NULL,
        RooftopId UNIQUEIDENTIFIER NOT NULL,
        PartId UNIQUEIDENTIFIER NOT NULL,
        Qty DECIMAL(18,4) NOT NULL,
        LastSaleAt DATETIME2(3) NULL,
        PRIMARY KEY (TenantId, PartId));

    INSERT @Delta (TenantId, RooftopId, PartId, Qty, LastSaleAt)
    SELECT i.TenantId, i.RooftopId, i.PartId, SUM(i.Quantity),
           MAX(CASE WHEN i.Kind IN (N'Sale', N'RoIssue') THEN i.OccurredAt END)
    FROM inserted i
    GROUP BY i.TenantId, i.RooftopId, i.PartId;

    -- Create missing stock rows first; the lock hints stop two concurrent first transactions from both inserting.
    INSERT parts.PartStock (Id, TenantId, RooftopId, PartId, OnHand, OnOrder, Reserved, Min, Max, CreatedAt, UpdatedAt)
    SELECT NEWID(), d.TenantId, d.RooftopId, d.PartId, 0, 0, 0, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME()
    FROM @Delta d
    WHERE NOT EXISTS (SELECT 1 FROM parts.PartStock s WITH (UPDLOCK, HOLDLOCK)
                      WHERE s.TenantId = d.TenantId AND s.PartId = d.PartId);

    UPDATE s
    SET OnHand = s.OnHand + d.Qty,
        LastSaleAt = CASE WHEN d.LastSaleAt IS NOT NULL AND (s.LastSaleAt IS NULL OR d.LastSaleAt > s.LastSaleAt)
                          THEN d.LastSaleAt ELSE s.LastSaleAt END,
        UpdatedAt = SYSUTCDATETIME()
    FROM parts.PartStock s
    JOIN @Delta d ON d.TenantId = s.TenantId AND d.PartId = s.PartId;
END
GO
CREATE OR ALTER TRIGGER parts.trg_PartTransaction_NoChange ON parts.PartTransaction
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50001, N'parts.PartTransaction is append-only: post a correcting transaction instead of changing or deleting one.', 1;
END
GO
-- Stock rows start empty: only the Apply trigger (nested, inserting OnHand = 0 then updating) may put quantity on one.
CREATE OR ALTER TRIGGER parts.trg_PartStock_InsertGuard ON parts.PartStock
AFTER INSERT
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM inserted WHERE OnHand <> 0 OR LastSaleAt IS NOT NULL)
        THROW 50002, N'parts.PartStock rows are created empty: OnHand and LastSaleAt change only through parts.PartTransaction.', 1;
END
