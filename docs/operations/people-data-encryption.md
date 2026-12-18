# People data encryption: rollout and key-loss runbook

The names and email addresses of a dealership's people (`platform.User`) are stored only as ciphertext under that dealership's own data
key, with a keyed fingerprint of the address for uniqueness and look-ups. Pending invitations and the change log hold no plain copy, and
no log line or migrator output carries any part of an address. This guide is for the operator who deploys DealerPlatform: what is
protected, which keys exist, how the four rollout steps behave and how to check them, what to do when a key goes missing, and what was
never verified. Written 18 Dec 2026, as built (design: `docs/superpowers/specs/2026-12-13-people-data-encryption-design.md`).

> The repository is public. Never put a vault name, key URI, tenant id, connection string or secret in this file or in a ticket. The
> examples use `example.com` and placeholders in angle brackets.

## 1. What is encrypted, and what is not

| Data | At rest | Notes |
|---|---|---|
| `platform.User` name and address | AES-256-GCM under the dealership's data key (`EmailEncrypted`, `DisplayNameEncrypted`, `EncryptionKeyId`), bound to the dealership, the column (`platform.User.Email`, `platform.User.DisplayName`) and the person's id | A value copied to another row, column or dealership does not decrypt. |
| The address's fingerprint (`platform.User.EmailFingerprint`, `binary(32)`) | HMAC-SHA256 under the dealership's fingerprint key | Unique per dealership (`UX_User_Tenant_EmailFingerprint`): the database still refuses two people with one address. |
| Invitations (`identity.Invite`) | The person's fingerprint only | No address since step (d). |
| Change log (`platform.AuditLog`, rows of a person) | `Email`, `DisplayName` and `IdentityProviderSubject` hold the markers `<set>`, `<changed>` or `<cleared>`, never a value | Old rows were rewritten by step (d). |
| Logs, problem answers, migrator output | Ids, counts and exception type names only | Not the address, its local part or its mail domain. |

The fingerprint is taken of the address after one normalisation: surrounding spaces removed, Unicode form C, upper case
(`ToUpperInvariant`), UTF-8 bytes. So letter case, surrounding spaces and composed or decomposed accents are one address (section 9).

Not changed by this work:

- CRM customer names, emails and phones (a separate project).
- The sign-in subject (`platform.User.IdentityProviderSubject`): plain, a random account id; the change log holds markers for it.
- Sign-in accounts (`identity.Account`, staff and dealership people alike). They already held every person's address, protected
  deterministically under the platform's personal-data key ring, which ASP.NET Core Data Protection protects with the key-encryption key.
  So a person's address exists twice at rest, both protected, under different keys.

Someone who holds both database access and the key-encryption key can read everything; so can the running application.

## 2. The keys

| Key | Stored in | Wrapped by | Notes |
|---|---|---|---|
| Data key (one active per dealership, retired ones kept) | `platform.TenantDataKey` (`KeyId`, `WrappedKey`, `KekId`, `ActivatedAt`, `RetiredAt`) | the key-encryption key | Created on first use. Retired keys still decrypt. Also used for the dealership's other encrypted fields. |
| Fingerprint key (one per dealership) | `platform.TenantFingerprintKey` (`KeyId`, `WrappedKey`, `KekId`, `ActivatedAt`) | the key-encryption key, bound to `tenant-fingerprint:{dealership id}` | 32 random bytes, created on first use by an invitation or by the migrator. It does not rotate with the data key. |
| Key-encryption key | Azure Key Vault (an RSA key; Local only in Development and Test) | | See [azure-key-vault.md](azure-key-vault.md). |

Unwrapped data keys and fingerprint keys are cached in each process for 10 minutes. Both key tables are under row-level security: a
session sees a dealership's key rows only with that dealership's id in `SESSION_CONTEXT` (section 4.4 has a query that visits each).

## 3. Requirements

- **ICU on every host.** The API and the Workers refuse to start without it, and the migrator refuses (exit code 4, or 2 for `--seed-dev`)
  whenever it would need to compute a fingerprint: globalization-invariant mode (`DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`,
  `InvariantGlobalization`) would give two spellings of one address two fingerprints. Some slim container images run in invariant mode by
  default: check the image.
- **Database collation `SQL_Latin1_General_CP1_CI_AS`** (Azure SQL Database's default). The address rules were recorded under it.
  `--verify-people` prints the collation and reports `People verification: FAILED.` (exit code 5) on any other, at every step, although
  nothing after step (c) depends on it and step (d) is not blocked by it (section 4.3).
- **`QUOTED_IDENTIFIER ON` for any write by hand** (`sqlcmd -I`). `sqlcmd` leaves it off by default, and SQL Server then refuses writes to
  tables with filtered indexes (error 1934); `platform.User` has one from step (a) until step (c).
- **The key-encryption key settings in the migrator's environment** when it needs them: `Security__Kek__Provider`,
  `Security__Kek__AzureKeyVault__KeyId` and, for a user-assigned identity, `Security__Kek__AzureKeyVault__ManagedIdentityClientId`. Without
  `DOTNET_ENVIRONMENT` the migrator assumes Production. With Key Vault, the migrator's check is a live round trip. It needs them:
  - while anyone is not converted yet (step (b));
  - for the run that applies step (d), which verifies every person first;
  - for `--verify-people`, every time;
  - for `--seed-dev` and `--create-operator`.

  A run with nobody to convert and settings that cannot be used prints `People: nobody needs converting; drift check skipped. <reason>`
  and goes on. After step (c), a run that does not apply step (d) needs no key at all.
- **EXECUTE on `[identity].usp_CreateInvite` for the API's and the Workers' login.** The start-up check (section 4.5) probes it. The
  runtime role `dp_app` holds it through `security.ProcAccess`; a login without it fails the probe and the host refuses to start with the
  "not at step (c)" message.

## 4. The migrator

### 4.1 Commands

```bash
# Migrate (every deploy). The connection string can also come from DEALERPLATFORM_ADMIN_CONNECTION.
DealerPlatform.Migrator "<admin-connection-string>"

# Read only, alone: check every person of every dealership.
DealerPlatform.Migrator "<admin-connection-string>" --verify-people
```

`--verify-people` reports, for each dealership: people converted, not converted and half converted (some encrypted columns set:
unreadable to the application); before step (c), names and addresses that differ from the plain columns; values that do not decrypt;
fingerprints that do not match the address; addresses that are one address once normalised (collisions); addresses with no fingerprint
(empty or ill-formed Unicode); dealerships whose keys do not unwrap; and the number of key rows of no dealership (section 7.5). It prints
dealership ids, person ids and counts only, never creates a key and writes nothing. It ends with `People verification: clean.` (exit 0) or
`People verification: FAILED.` (exit 5).

### 4.2 Exit codes

| Code | Meaning | What changed |
|---|---|---|
| 0 | Done. | As printed. |
| 1, 2, 3 | Usage; `--seed-dev` refused; `--create-operator` refused or failed. | Nothing (2, 3: checked first). |
| 4 | A key that is needed cannot be used: the key-encryption key settings are missing or wrong, the vault cannot be reached, none of the existing dealership keys unwraps ("is it another environment's key?"), or ICU is missing. Raised when people need converting, when step (d) is due, and by `--verify-people`. | Nothing. |
| 5 | Not complete; the run stopped where it was safe (below). | See below. |
| 6 | Anything else. The output gives the exception's types, the SQL error numbers and the stack trace, never a message (a SQL Server message can quote a duplicate key value). Examples: the SQL errors below, a lock timeout (1222), an online rebuild that gave up, a cancelled run. | Each step is re-runnable: fix the cause and run again. |

Exit code 5 means one of:

- **The backfill is incomplete while step (c) is still to be applied**: collisions, addresses with no fingerprint, dealerships skipped
  (keys that do not unwrap, or the People lock busy three times), or the key-encryption key lost mid-run. Batches already committed stay;
  nothing of step (c) and nothing after the backfill (no account migration, no procedure, no policy, no grant) was applied.
- **Invitations step (c) could never resolve** (of no existing dealership, or of a person who is gone in a dealership with no people).
  Counted before anything changes; nothing was changed (section 6.2).
- **Step (d) is due and the verification before it is not clean.** Nothing was changed.
- **`--verify-people` found a problem.**

For a deploy pipeline: exit 5 fails the step although the application that was running keeps working. Do not start the new build after
it: the new build refuses to start anyway (section 4.5).

SQL errors that reach the output as exit 6 (`SQL error <number>`):

| Error | Raised by | Meaning |
|---|---|---|
| 50160 | `011_people_conversion_guard.sql`, first in steps (c) and (d) | Some person is not fully converted (counts only). Nothing of the step was applied. |
| 50161 | `PeopleEncryptedRequired`'s Down only | Migrating down past step (c) refused: people share a plain address. Production is roll-forward only. |
| 50162 | the superseded `[identity].usp_CreateInvite`, `platform.usp_AcceptInviteLink`, `platform.usp_CreateTenant`, since step (c) | Any caller of the old procedures (a build older than the Tasks 1 to 6 build). |
| 50163 | `PeoplePlaintextRemoved` | Step (d) refused: the account migration `IdentityInviteFingerprintRequired` has not run. The migrator always runs it first; this guards other runners. |
| 50164 | `IdentityInvitePlaintextRemoved` | The invitation's step (d) refused: `platform.User` still has its plain `Email`. The migrator always applies the platform step first; this guards other runners. |

### 4.3 What it prints

Fixed lines, with counts and ids where shown as `<n>` or `<id>`:

- Backfill, per batch: `Dealership <id>: batch committed, <n> converted, <n> repaired.`; per problem: `Dealership <id>: <n> people share an
  address once addresses are normalised (fingerprint collision); each was left exactly as it was and everyone else is converted: <ids>.`,
  `... have an address with no fingerprint ...`, `Dealership <id>: skipped, its keys do not unwrap (CryptographicException).`,
  `Dealership <id>: skipped, the People lock was not granted or the batch was a deadlock victim 3 times (...)`; then the summary
  `People backfill: <n> of <n> dealerships visited, <n> converted, <n> repaired, <n> collisions, <n> without a fingerprint, <n> dealerships
  skipped, <n> changed during the run, <n> still not converted, in <s> s. Complete.` (or `Incomplete, run again once the problems above
  are resolved.`).
- Step (c): `Invitations: <n> given their person's fingerprint, <n> void (address changed) and <n> orphaned deleted.`
- A run that applies (or completes) step (c): `People data encryption step (d) (the plain name and address columns removed) was not
  applied: this run applied step (c). Check every person with --verify-people, then run the migrator again with the key settings.`
- Step (d): first the whole `--verify-people` report; then `People audit rewrite: <n> dealership(s) visited; change-log rows given
  markers: <n> for Email, <n> for DisplayName, <n> for IdentityProviderSubject.`, `People audit rewrite: <n> change-log row(s) belong to no
  dealership in platform.Tenant and were not checked.` (section 8), and one `People data encryption step (d): <table> rebuilt online.` (or
  `rebuilt offline (this edition has no online rebuild).`) for `platform.User`, `platform.AuditLog` and `identity.Invite`.
- Always last on success: `Database migrated.`

Before step (d) the run prints the verification report. On a database whose collation is not `SQL_Latin1_General_CP1_CI_AS`, that
report ends `People verification: FAILED.` and the run then applies step (d) anyway, because the collation does not decide whether step
(d) is safe. Read the report's lines, not only its last one.

### 4.4 Read-only checks for an operator

All read only. Run with `sqlcmd -I` as the database owner (the migrator's login).

Where the database is:

```sql
SELECT CASE
         WHEN COL_LENGTH(N'platform.User', N'EmailEncrypted') IS NULL THEN N'before step (a)'
         WHEN COLUMNPROPERTY(OBJECT_ID(N'platform.[User]'), N'EmailFingerprint', 'AllowsNull') = 1 THEN N'step (a) applied, step (c) not'
         WHEN COL_LENGTH(N'platform.User', N'Email') IS NOT NULL THEN N'step (c) applied, step (d) not'
         ELSE N'step (d) applied'
       END AS PeopleRolloutStep,
       CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128)) AS DatabaseCollation;
SELECT MigrationId FROM dbo.__EFMigrationsHistory WHERE MigrationId LIKE N'%People%'
UNION ALL
SELECT MigrationId FROM [identity].__AccountsMigrationsHistory WHERE MigrationId LIKE N'%IdentityInvite%';
SELECT COUNT(*) AS ModulesWithQuotedIdentifierOff FROM sys.sql_modules WHERE uses_quoted_identifier = 0;  -- expect 0
```

The size of the tables step (d) rebuilds:

```sql
SELECT OBJECT_SCHEMA_NAME(object_id) + N'.' + OBJECT_NAME(object_id) AS TableName,
       SUM(IIF(index_id IN (0, 1), row_count, 0)) AS TableRows,
       SUM(reserved_page_count) * 8 / 1024 AS ReservedMB
FROM sys.dm_db_partition_stats
WHERE object_id IN (OBJECT_ID(N'platform.[User]'), OBJECT_ID(N'platform.AuditLog'), OBJECT_ID(N'[identity].Invite'))
GROUP BY object_id;
```

Statistics and indexes on the plain columns step (d) drops (expect none; see section 5.4):

```sql
SELECT OBJECT_SCHEMA_NAME(s.object_id) + N'.' + OBJECT_NAME(s.object_id) AS TableName, c.name AS ColumnName,
       s.name AS StatisticsName, s.auto_created AS AutoCreated, s.user_created AS UserCreated,
       IIF(EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = s.object_id AND i.index_id = s.stats_id), 1, 0) AS IsIndex
FROM sys.stats s
JOIN sys.stats_columns sc ON sc.object_id = s.object_id AND sc.stats_id = s.stats_id
JOIN sys.columns c ON c.object_id = sc.object_id AND c.column_id = sc.column_id
WHERE (s.object_id = OBJECT_ID(N'platform.[User]') AND c.name IN (N'Email', N'DisplayName'))
   OR (s.object_id = OBJECT_ID(N'[identity].Invite') AND c.name = N'Email');
```

The query that lists every dealership's key versions is in [azure-key-vault.md](azure-key-vault.md); the one for invitations step (c)
cannot resolve is in section 6.2.

### 4.5 The start-up check

The API and the Workers built from Task 7 on refuse to start unless step (c) is applied in full: `platform.User.EmailFingerprint` is NOT
NULL, the plain `Email` has its empty default or is gone (step (d)), and the superseded `[identity].usp_CreateInvite` answers 50162. That
last probe runs inside a transaction that is rolled back, with a random person id; it proves the migrator finished the run, its account
migration and its procedures included. The refusal says: "The database is not at rollout step (c) of people data encryption ... Run the
migrator for this build first." and names no person. When it passes, each host logs `The database is at rollout step (c) of people data
encryption.` (also at step (d)). The check runs in every environment except `Test`.

## 5. Rollout, step by step

Production is roll-forward only: the schema never goes back. Run `--verify-people` before and after each step and keep the output. The
steps are migrations; which build applies them depends on what is merged, so each step below says what a run does, whatever the build.

**A database with no people** (a new environment): one migrator run of a build containing every step applies all four, with no key
needed for people.

**A database with people**, deployed with a build containing every step: the first run converts everyone, applies step (c) and holds step
(d) back with its line (exit 0); the second run (the next deploy) verifies everyone and removes the plain columns for good. The deploy
order of the plan still applies when builds are deployed one by one: a build that applies step (c) only after a build with Tasks 1 to 6
runs on every instance and `--verify-people` is clean; a build that applies step (d) only after a build with Task 7 runs on every instance.
Deploys do not overlap.

### 5.1 Step (a): migration `PeopleEncryptedColumns`

- **Does:** adds the nullable encrypted columns and the filtered fingerprint index to `platform.User`, `platform.TenantFingerprintKey`,
  `identity.Invite.EmailFingerprint`, and the successor procedures `usp_CreateInviteV2`, `usp_AcceptInviteLinkV2`, `usp_CreateTenantV2`.
- **Key:** not needed for this step.
- **Verify:** before it, `--verify-people` says `The encrypted people columns do not exist yet: <n> people in <n> dealerships are not
  converted.` (exit 5, expected); after it, everyone is listed as not converted (exit 5, expected) until step (b).
- **Application rollback:** any older build runs on this schema.

### 5.2 Step (b): the backfill

- **Does:** on every migrator run until step (c) is applied, converts every person of every dealership (Closed ones too), dealership by
  dealership, in batches of 200 under the dealership's People lock (the lock the application's People writes take; 30 s wait, 3 tries).
  Missing data and fingerprint keys are created first, outside the lock. `UpdatedAt` is not touched and no change-log row is written: the
  migrator output is the record. While the plain columns are the truth, a converted row whose name or address differs from them (an older
  build renamed the person in the plain column only), does not decrypt or has a wrong fingerprint is written again from them
  ("repaired"). Every such run reads every person: 9.4 s for 360 people in 304 dealerships on a development machine.
- **Key:** required (exit 4 without it, nothing changed). Before converting, every existing dealership key is unwrapped once: if none
  unwraps the key-encryption key is the wrong one (exit 4); a dealership whose keys do not unwrap is skipped (exit 5).
- **Verify after:** `People verification: clean.`, exit 0.
- **Problems:** collisions and addresses without a fingerprint (section 6.1); an interrupted run is finished by the next one.
- **Application rollback:** to the Task 1 build or older is safe; people it creates or renames are converted or repaired by the next run.

### 5.3 Step (c): migrations `PeopleEncryptedRequired` and `IdentityInviteFingerprintRequired`

- **Precondition:** `--verify-people` clean; the Tasks 1 to 6 build on every instance.
- **Does, in one run:**
  1. Before anything changes: counts the invitations step (c) could never resolve; any found: exit 5, nothing changed (section 6.2).
  2. The backfill (5.2); if anyone is left unconverted: exit 5, the run stops there.
  3. `PeopleEncryptedRequired`: the guard (50160), then the four encrypted columns NOT NULL, the plain unique index dropped, the fingerprint
     index unique without filter, the plain columns given an empty default.
  4. `IdentityInviteFingerprintRequired`: every used invitation, and every unused one whose address is still the person's, gets the
     person's fingerprint; unused invitations whose address no longer matches the person's, and invitations whose person is gone, are
     deleted (they could never be accepted); prints the three counts. Then the fingerprint becomes required.
  5. The procedures are re-applied: the three superseded ones refuse with 50162.
  6. Step (d) is held back, with its line; exit 0.
- **Step (c) is three separately committed pieces** (4.5 lists them). A run that dies between them leaves step (c) half applied: the
  new build refuses to start, the old one keeps running, and the next migrator run completes step (c) and holds step (d) back again.
- **Key:** only for the backfill (when anyone needs converting). After step (c) the migrator does no people work and needs no key, except
  for step (d).
- **Verify after:** clean, with `Rollout step (c) is applied: decrypted values are not compared with the plain columns.`
- **What dealers notice:** section 9.
- **Application rollback:**
  - To the Tasks 1 to 6 build: safe. It reads the encrypted columns and writes plain copies again for the people it creates or renames,
    until step (d). Its own migrator then exits 5 on every run (people created after the switch have empty plain addresses) and
    re-applies that build's procedure bodies (working `usp_CreateInvite`, `usp_AcceptInviteLink`, `usp_CreateTenant`). So before starting a
    newer build again, run the newer build's migrator again: the newer build's start-up check refuses to start until it has.
  - To anything older than the Tasks 1 to 6 build: not safe (its writes leave the required encrypted columns empty and fail).
- **A held-back run and the previous build:** any run of a build with Task 8 installs the newer `platform.usp_CreateTenantV2`, which no
  longer takes the plain administrator name and address. A Tasks 1 to 6 build still passes them, so its "create dealer" then fails (SQL
  error 8144) until a build with Task 7 or later serves. Reading and writing people keeps working.

### 5.4 Step (d): migrations `PeoplePlaintextRemoved` and `IdentityInvitePlaintextRemoved`

- **Precondition:** a build with Task 7 or later on every instance (an older build reads the plain columns); `--verify-people` clean;
  the size of `platform.AuditLog` known (section 4.4); no statistics or index on the plain columns except those SQL Server created by
  itself (`AutoCreated = 1`): any other makes the drop fail with error 5074 (exit 6, nothing lost; remove it and run again). Automatic
  tuning can create such indexes.
- **When:** only in a run that starts with step (c) applied in full; never in the run that applied or completed step (c). That is, the
  deploy after the step (c) deploy, or the second migrator run of a build that contains both.
- **Does:** first a read-only verification of every person with the key: exit 4 without a usable key, exit 5 when not clean; nothing
  changed either way. Then, not as one transaction:
  1. 50163 unless the account half of step (c) ran; the guard 011 (50160).
  2. The change-log rewrite (`013_people_audit_rewrite.sql`): per dealership, in batches of 1000 rows each in its own transaction, the
     person's `Email`, `DisplayName` and `IdentityProviderSubject` values in old rows become markers. A re-run changes nothing.
  3. The count of change-log rows of no dealership (section 8).
  4. The two defaults and columns of `platform.User` dropped, in one transaction per attempt with a 3 s lock timeout, at most 5 attempts
     5 s apart. While an attempt waits for its lock, the application's requests for `platform.User` queue behind it: a stall of up to 3 s
     per attempt is possible. After the fifth timeout the run fails (exit 6); run it again.
  5. `platform.User`, then `platform.AuditLog`, each rebuilt by a command of its own: online where the engine allows it (Azure SQL
     Database, Enterprise, Developer), waiting at low priority for at most a minute and then giving up rather than blocking the application
     (exit 6: run again); offline elsewhere (the table is locked while it is rebuilt).
  6. `IdentityInvitePlaintextRemoved`: 50164 unless `platform.User`'s `Email` is gone; the invitation's address dropped (same retries);
     `identity.Invite` rebuilt.

  Each statement may run for up to 7200 s. A run that fails anywhere is finished by the next run; EF Core records a migration only at its
  end, so a failed run starts that migration over, both rebuilds included. Rehearse the run on a copy of the production database first:
  the `platform.AuditLog` rebuild's duration has not been measured at production size. On a development database the whole run took
  11.9 s for 392 people in 330 dealerships.
- **Verify after:** clean, with `Rollout step (d) is applied: the plain columns are gone.`
- **Application rollback:** only to a build with Task 7 whose start-up check accepts a database without the plain `Email` column (the
  Task 7 review fix); never older. Nothing brings the plain values back: the Downs add empty columns.

## 6. Problems before step (c)

### 6.1 Collisions and addresses without a fingerprint

Two people of one dealership collide when their addresses are one address once normalised, although the old unique index allowed both.
The pairs recorded when this was built: surrounding spaces; micro sign and Greek mu; long s and s; Kelvin sign and K; Ohm sign and Greek
capital omega; a CJK compatibility ideograph and its unified ideograph; Greek ano teleia and middle dot. Letter-case variants cannot exist
(the old index refused them). An address with no fingerprint is empty or ill-formed Unicode.

What happens: every member of a colliding group, and every address without a fingerprint, is left exactly as it was; everyone else is
converted; the output names the dealership and the person ids; exit 5; step (c) is not applied.

No screen or tool changes an address. Resolve it by hand in SQL, then run the migrator again:

1. Look at the people the migrator named (read only; this shows their plain values to you):

   ```sql
   DECLARE @Dealership uniqueidentifier = '<dealership id>';
   EXEC sys.sp_set_session_context @key = N'TenantId', @value = @Dealership;
   SELECT Id, Status, IIF(IdentityProviderSubject IS NULL, N'no', N'yes') AS Joined,
          IIF(EmailFingerprint IS NULL, N'no', N'yes') AS Converted, Email, DisplayName, CreatedAt
   FROM platform.[User]
   WHERE TenantId = @Dealership AND Id IN ('<person id>', '<person id>');
   EXEC sys.sp_set_session_context @key = N'TenantId', @value = NULL;
   ```

2. Agree with the dealership which person keeps the address, and which address the other one gets.
3. Change the other person's address (`sqlcmd -I`; no change-log row is written by a change made this way):

   ```sql
   SET XACT_ABORT ON;
   DECLARE @Dealership uniqueidentifier = '<dealership id>';
   DECLARE @Person uniqueidentifier = '<person id>';
   DECLARE @NewAddress nvarchar(320) = N'<new address, for example someone@example.com>';
   EXEC sys.sp_set_session_context @key = N'TenantId', @value = @Dealership;
   BEGIN TRANSACTION;
   UPDATE platform.[User] SET Email = @NewAddress WHERE TenantId = @Dealership AND Id = @Person;
   IF @@ROWCOUNT <> 1
       THROW 50000, N'Expected exactly one person: nothing was changed.', 1;
   COMMIT TRANSACTION;
   EXEC sys.sp_set_session_context @key = N'TenantId', @value = NULL;
   ```

   A person who has joined keeps signing in with their sign-in account's own address (`identity.Account`), which this does not change;
   emails from the dealership's People page then go to the new address.
4. Run the migrator again; it converts both.

From step (c) on a collision cannot arise: the fingerprint index refuses the second address. `--verify-people` still reports one, by
grouping the decrypted addresses.

### 6.2 Invitations step (c) cannot resolve

The migrator counts them before it changes anything and stops with exit 5: invitations of a dealership that does not exist, and
invitations of a person who is gone in a dealership with no people at all. To see them by dealership id beforehand (read only):

```sql
SET NOCOUNT ON;
-- The dealership list, read as a temporary member of dp_platform inside a transaction that is rolled back
-- (a table variable keeps its rows after a rollback; the temporary user does not survive it).
DECLARE @Tenants TABLE (Id uniqueidentifier NOT NULL PRIMARY KEY);
BEGIN TRANSACTION;
CREATE USER [dp_runbook_tenant_list] WITHOUT LOGIN;
ALTER ROLE dp_platform ADD MEMBER [dp_runbook_tenant_list];
EXECUTE AS USER = N'dp_runbook_tenant_list';
INSERT @Tenants (Id) SELECT Id FROM platform.Tenant;
REVERT;
ROLLBACK TRANSACTION;

-- Invitations without a fingerprint (before step (a) the column does not exist: drop the condition, every invitation counts).
DECLARE @Open TABLE (TenantId uniqueidentifier NOT NULL PRIMARY KEY, Invitations int NOT NULL, Dealership bit NOT NULL, People bit NULL);
INSERT @Open (TenantId, Invitations, Dealership)
SELECT i.TenantId, COUNT(*), IIF(EXISTS (SELECT 1 FROM @Tenants t WHERE t.Id = i.TenantId), 1, 0)
FROM [identity].Invite i WHERE i.EmailFingerprint IS NULL GROUP BY i.TenantId;

DECLARE @T uniqueidentifier;
DECLARE dealerships CURSOR LOCAL FAST_FORWARD FOR SELECT TenantId FROM @Open WHERE Dealership = 1;
OPEN dealerships;
FETCH NEXT FROM dealerships INTO @T;
WHILE @@FETCH_STATUS = 0
BEGIN
    EXEC sys.sp_set_session_context @key = N'TenantId', @value = @T;
    UPDATE @Open SET People = IIF(EXISTS (SELECT 1 FROM platform.[User] WHERE TenantId = @T), 1, 0) WHERE TenantId = @T;
    FETCH NEXT FROM dealerships INTO @T;
END;
CLOSE dealerships;
DEALLOCATE dealerships;
EXEC sys.sp_set_session_context @key = N'TenantId', @value = NULL;

SELECT TenantId, Invitations, IIF(Dealership = 0, N'no such dealership', N'dealership without people') AS Why
FROM @Open WHERE Dealership = 0 OR People = 0;
```

None of them can ever be accepted. Delete them per dealership id the list names (`sqlcmd -I`; `identity.Invite` is outside row-level
security), then run the migrator again:

```sql
SET XACT_ABORT ON;
DECLARE @Dealership uniqueidentifier = '<dealership id from the list>';
BEGIN TRANSACTION;
DELETE [identity].Invite WHERE TenantId = @Dealership AND EmailFingerprint IS NULL;
SELECT @@ROWCOUNT AS Deleted;
COMMIT TRANSACTION;
```

Step (c) itself also deletes, and counts in its output, unused invitations whose address no longer matches the person's (an address
changed by hand) and invitations whose person is gone in a dealership that has people.

## 7. Key outage and key loss

### 7.1 The key-encryption key cannot be reached

Nothing is lost. Keys already unwrapped keep working in each process for up to 10 minutes. A request that needs a key that is not cached
answers 503 `service-unavailable` ("The service is temporarily unavailable.", "Try again in a moment.") and logs one Error line with the
exception type only. Once a data-key unwrap has failed that way, the process answers at once, without asking the vault, for the next 10
seconds (per process, for every dealership): so a vault that has recovered can still mean up to 10 s of 503s. Fingerprint keys have no
such window: each address check asks the vault again. `/api/me` does not fail: the page header shows "Name unavailable" and no address,
with one Warning line. The migrator exits 4.

### 7.2 A data key row lost, or its wrapped key altered

That dealership's names and addresses written under that key cannot be read. Lists show "Name unavailable" for those people; an email to
one of them is reported as not sent; a customer message that uses a salesperson field of one of them is refused; renaming one answers
503. Sign-in is not affected: sign-in accounts hold their own protected address. `--verify-people` lists the people as "Does not decrypt"
or the dealership under "Dealerships whose keys do not unwrap". To recover, restore the row from a backup (for example a point-in-time
restore to a new database, then copy the dealership's `platform.TenantDataKey` row back, with the dealership in `SESSION_CONTEXT`).

### 7.3 A fingerprint key row lost

Invitations of that dealership (the dealer's and staff's) answer 503 and no new key is created; pending invitations of the dealership
cannot be accepted (the link is reported as expired or used); renames still work. Restore the row from a backup as in 7.2.

Creating a new fingerprint key instead means recomputing, under the dealership's People lock, the fingerprint of every person of the
dealership (decrypting each address with the data key) and of each of its invitations, in one transaction. No tool for this exists, and
none is needed today: build it before a fingerprint key ever has to be replaced or rotated.

### 7.4 A key-encryption key version disabled or deleted

Everything wrapped under that version stops working: the dealerships' data keys and fingerprint keys, and the ASP.NET Core Data Protection
key ring, which protects sign-in cookies and the sign-in accounts' personal-data key. So sign-in fails too. Recover the version (Key Vault
soft-delete and purge protection: [azure-key-vault.md](azure-key-vault.md)) and never disable or delete a version while anything
references it; the query there lists the versions in use, fingerprint keys included.

### 7.5 Key rows of no dealership

A "create dealer" that fails after encrypting the first administrator (an unknown plan or time zone, for example) leaves a data key and a
fingerprint key for a dealership that never existed. They are harmless and are kept. `--verify-people` counts them (row-level security
hides their ids).

## 8. What remains after step (d)

- **Backups.** Azure SQL Database point-in-time backups (full, differential and log) taken before step (d) still hold the plain names and
  addresses until their retention period has passed; long-term retention backups, database copies, exports and the backups of deleted
  databases until their own retention ends. This guide prescribes nothing about them.
- **Free pages.** Pages freed by the dropped plain unique index (step (c)) and by the three rebuilds (`platform.User`, `platform.AuditLog`,
  `identity.Invite`) are not overwritten; earlier row versions stay in the version store until it is cleaned up; the transaction log holds
  what was written. Transparent data encryption protects them at rest. That no page of the three tables still holds a seeded value after
  the rebuilds was checked only in the test container (`DBCC PAGE`), never on Azure.
- **Change-log rows of a dealership missing from `platform.Tenant`.** Row-level security hides them from every session, so the rewrite
  cannot see them; step (d) prints their number (all kinds of rows, not only a person's). Nothing in the product deletes a dealership,
  so expect 0.
- **The sign-in accounts' protected addresses** (`identity.Account`), unchanged by design.

## 9. What dealers and staff notice

- **One address, one person, by the fingerprint.** Letter case, surrounding spaces and composed or decomposed accents are the same
  address, as before. Since step (c):
  - An address with full-width letters, or with sharp s ("straße" beside "strasse"), is a different address from the ordinary spelling:
    inviting it beside an existing person creates a second person, and accepting that invitation succeeds (the sign-in accounts call the
    two different too).
  - Beside a person stored as "kım@..." (dotless i), "kim@..." is now allowed (it was refused).
  - Beside a person stored as "ſam@..." (long s) or "µu@..." (micro sign), "sam@..." or "μu@..." is now refused (it was allowed); the
    Kelvin sign, the Ohm sign and the other pairs of section 6.1 likewise.
- **Name order.** The staff console lists a dealership's people in the application's order: names with a hyphen or an apostrophe, and
  names that differ only in case, can move (Ann-Marie before Anna, O'Brien before Oakley, upper case first). The dealer's People page sorts
  in the browser, as before.
- **"Name unavailable"** where a person's name cannot be decrypted (section 7.2), and 503 answers during a key-encryption key outage
  (section 7.1).

## 10. What was never verified

- **Azure SQL Database itself.** Every run was on the SQL Server 2022 container. The statements used (online `ALTER TABLE ... REBUILD`
  with `WAIT_AT_LOW_PRIORITY` on tables with large-object columns, `CREATE USER WITHOUT LOGIN` and `EXECUTE AS USER` inside a transaction,
  `SET LOCK_TIMEOUT`, `OPENJSON`) are documented as supported there; whether an online rebuild there rewrites every large-object page, and
  how long the persistent version store keeps the old versions of rewritten rows, was not seen.
- **A live Key Vault.** Tests use an offline fake; the live test runs only when configured.
- **More than one instance.** Key caches, the 10 s window and the People lock were tested in one process.
- **Durations at production size.** The `platform.AuditLog` rewrite and rebuild against the 7200 s statement limit (rehearse on a
  production copy); the schema-lock waits of step (c)'s column changes and of step (d)'s drops and rebuilds under live traffic; a
  key-vault round trip held under a dealership's People lock during the backfill (a retired key id, or a key whose cache expired between
  batches); the backfill for hundreds of dealerships from a distant runner (estimated minutes).
- **Production logins.** That the production API and Workers logins hold EXECUTE on `[identity].usp_CreateInvite` and can read the
  metadata the start-up check reads (`dp_app` does on the development stack).
- **Statistics or indexes on the plain columns** created in production by hand or by automatic tuning (section 5.4).
