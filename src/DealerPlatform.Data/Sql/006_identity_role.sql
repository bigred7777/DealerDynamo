-- dp_identity: the account store (ASP.NET Core Identity, AccountsDbContext, ConnectionStrings:Identity). It holds DML on schema
-- identity (granted by the AccountsDbContext migration that creates the schema) and EXECUTE on platform.usp_AcceptInviteLink
-- (Repeatable/109), nothing else. It is not a member of dp_app, so tenant data stays out of its reach; dp_app and dp_platform get
-- nothing on schema identity. usp_ApplyGrants checks it is a member of no role and owns no schema.
IF DATABASE_PRINCIPAL_ID(N'dp_identity') IS NULL
    CREATE ROLE dp_identity AUTHORIZATION dbo;
