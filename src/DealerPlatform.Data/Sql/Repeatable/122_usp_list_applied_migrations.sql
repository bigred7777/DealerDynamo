-- Lists the applied migrations of both chains, for the start-up check of the API and the Workers (DealerPlatform.Identity.Schema): one row
-- per migration, Chain 'Platform' (dbo.__EFMigrationsHistory) or 'Accounts' (identity.__AccountsMigrationsHistory). Migration ids only.
-- EXECUTE for dp_app through security.ProcAccess (migration MigrationHistoryReader); no login gets any right on either table.
-- No EXECUTE AS: it reads both tables by ownership chaining (all three schemas are dbo's). It cannot ask OBJECT_ID whether the account
-- chain's table exists: metadata visibility follows the caller, who may not see it. Where that chain never ran the call fails with error 208,
-- and the start-up check reads that as "the migrator has not completed".
CREATE OR ALTER PROCEDURE platform.usp_ListAppliedMigrations
AS
BEGIN
    SET NOCOUNT ON;

    SELECT N'Platform' AS Chain, h.MigrationId
    FROM dbo.__EFMigrationsHistory h
    UNION ALL
    SELECT N'Accounts', a.MigrationId
    FROM [identity].__AccountsMigrationsHistory a;
END
