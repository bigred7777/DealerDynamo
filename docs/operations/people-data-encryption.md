# People data encryption: rollout and key-loss runbook

The names and email addresses of a dealership's people (`platform.User`) are stored only as ciphertext under that dealership's own data
key, with a keyed fingerprint of the address for uniqueness and look-ups. Pending invitations and the change log hold no plain copy, and
no log line or migrator output carries any part of an address. This guide is for the operator who deploys DealerPlatform: what is
protected, which keys exist, how the four rollout steps behave and how to check them, what to do when a key goes missing, and what was
never verified. Written 18 Dec 2026, as built (design: `docs/superpowers/specs/2026-12-13-people-data-encryption-design.md`).

> The repository is public. Never put a vault name, key URI, tenant id, connection string or secret in this file or in a ticket. The
> examples use `example.com` and placeholders in angle brackets.

Builds are named here by commit on the branch `feat/people-data-encryption`: **the Tasks 1 to 6 build** is a build of commit 6748d23 (or of
any commit from 010a54c up to it); **a Task 7 build** contains db48156; **the step (c) start-up fix** is commit 204b279; **a Task 8 build**
contains 0c9fc8b; **this build** is the final review fix (the switch `--remove-plain-people` and the completion marker, migration
`MigratorRunMarker`). Only a build of this build or later is meant for production; the older ones are named because a deploy may have
started from one of them.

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
| Fingerprint key (one per dealership) | `platform.TenantFingerprintKey` (`KeyId`, `WrappedKey`, `KekId`, `ActivatedAt`) | the key-encryption key, bound to `tenant-fingerprint:{dealership id}` | 32 random bytes, created on first use: by a dealer's or staff invitation, by "create dealer" (encrypting the first administrator), by the migrator's backfill, or by `--seed-dev`. Never created for a dealership whose people already have fingerprints (section 7.3). It does not rotate with the data key. |
| Key-encryption key | Azure Key Vault (an RSA key; Local only in Development and Test) | | See [azure-key-vault.md](azure-key-vault.md). |

Unwrapped data keys and fingerprint keys are cached in each process for 10 minutes. Both key tables are under row-level security: a
session sees a dealership's key rows only with that dealership's id in `SESSION_CONTEXT` (the query in azure-key-vault.md visits each).

## 3. Requirements

- **ICU on every host.** The API and the Workers refuse to start without it, and the migrator refuses (exit code 4, or 2 for `--seed-dev`)
  whenever it would need to compute a fingerprint: globalization-invariant mode (`DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`,
  `InvariantGlobalization`) would give two spellings of one address two fingerprints. Some slim container images run in invariant mode by
  default: check the image.
- **After a .NET major version, ICU or base-image upgrade, run `--verify-people` before the new build serves traffic.** A fingerprint
  depends on the runtime's Unicode tables; the start-up check proves only that composition works. If a letter's upper-case form changed,
  `--verify-people` lists the people under "Fingerprint does not match the address" (exit 5): do not serve that build.
- **Database collation `SQL_Latin1_General_CP1_CI_AS`** (Azure SQL Database's default). The address rules were recorded under it.
  `--verify-people` prints the collation and, on any other, a line `Warning: the collation is not SQL_Latin1_General_CP1_CI_AS. Nothing
  here depends on it; it is reported only.` It does not make the verification fail and does not block step (d): the backfill and the
  verification normalise, compare and group addresses in the application, not in SQL. The one comparison made in SQL is step (c)'s
  invitation fill (`Invite.Email = User.Email`): under a collation that tells two spellings apart it can delete an unused invitation as
  "address changed" (send it again afterwards).
- **`QUOTED_IDENTIFIER ON` for any write by hand** (`sqlcmd -I`). `sqlcmd` leaves it off by default, and SQL Server then refuses writes to
  tables with filtered indexes (error 1934); `platform.User` has one from step (a) until step (c).
- **The key-encryption key settings in the migrator's environment** when it needs them: `Security__Kek__Provider`,
  `Security__Kek__AzureKeyVault__KeyId` and, for a user-assigned identity, `Security__Kek__AzureKeyVault__ManagedIdentityClientId`. Without
  `DOTNET_ENVIRONMENT` the migrator assumes Production. With Key Vault, the migrator's check is a live round trip. It needs them:
  - while anyone is not converted yet (step (b));
  - for the run that applies step (c) on a database with people (it checks every converted person against the plain columns first: the
    last moment they are the truth);
  - for a run given `--remove-plain-people` that applies step (d) (it verifies every person first);
  - for `--verify-people`, every time;
  - for `--seed-dev` and `--create-operator`.

  Before step (c), a run on a database with no person at all and settings that cannot be used prints `People: nobody needs converting;
  drift check skipped. <reason>` and goes on. After step (c), a run without `--remove-plain-people` needs no key.
- **EXECUTE on `[identity].usp_CreateInvite` and SELECT on `platform.MigratorMarker` for the API's and the Workers' login.** The start-up
  check (section 4.5) uses both. The runtime role `dp_app` holds both, through `security.ProcAccess` and `security.TableAccess`
  (`ReadOnly`); a login without them fails the check and the host refuses to start with the "not at step (c)" message. The general check of
  the database's migrations uses EXECUTE on `platform.usp_ListAppliedMigrations`, which `dp_app` also holds through `security.ProcAccess`.
- **The migrator's login can read `sys.dm_db_partition_stats`** (VIEW DATABASE STATE): `--verify-people` and step (d) count rows with it.
  The database owner can.

## 4. The migrator

### 4.1 Commands

```bash
# Migrate (every deploy). The connection string can also come from DEALERPLATFORM_ADMIN_CONNECTION.
DealerPlatform.Migrator "<admin-connection-string>"

# Migrate, and allow rollout step (d) (the plain name and address columns removed for good). See section 5.4 before using it.
DealerPlatform.Migrator "<admin-connection-string>" --remove-plain-people

# Read only, alone: check every person of every dealership.
DealerPlatform.Migrator "<admin-connection-string>" --verify-people
```

**Every form but `--verify-people` migrates first, under the same rules**: `--create-operator <email>` and `--seed-dev` apply the pending
migrations before they do their own work, so at step (c) they are runs like any other. On a database with people, none of them applies step
(d) without `--remove-plain-people`, and with it only under the conditions of section 5.4.

**Arguments are checked first.** Any argument beginning with `--` that is not one of `--remove-plain-people`, `--seed-dev`,
`--create-operator` and `--verify-people`, and a second positional argument (the connection string is the only one), is refused before
anything touches the database: `Unknown argument <name>. Nothing was changed.` or `Unexpected argument at position <n>: ...`
(exit 1). So a misspelt `--verify-people` never turns into a migrating run. The line names the switch only up to any `=` (and not at all
when it is not a plain switch name), and never prints an extra positional argument (it may be a connection string with a password).

`--verify-people` reports, for each dealership: people converted, not converted and half converted (some encrypted columns set:
unreadable to the application); before step (c), names and addresses that differ from the plain columns; values that do not decrypt;
fingerprints that do not match the address; addresses that are one address once normalised (collisions); addresses with no fingerprint
(empty or ill-formed Unicode); dealerships whose keys do not unwrap; the number of key rows of no dealership (section 7.5); the number of
people of a dealership missing from `platform.Tenant` (section 6.3); and the collation warning (section 3). It prints dealership ids,
person ids and counts only, never creates a key and writes nothing. How it ends:

- `People verification: clean.` (exit 0) or `People verification: FAILED.` (exit 5);
- before step (a): `The encrypted people columns do not exist yet: <n> people in <n> dealerships are not converted.` and no verdict line
  (exit 5);
- exit 4 when the key settings or ICU cannot be used (`Refusing --verify-people: ...`) or the vault cannot be reached mid-way
  (`--verify-people stopped: ...`); exit 6 on any other failure; exit 1 when combined with another switch.

The migrations' statement timeout is 7200 s. Set `DEALERPLATFORM_MIGRATION_COMMAND_TIMEOUT_SECONDS` to a whole number of seconds to change
it (0: no limit); anything else is a usage error (exit 1, nothing changed).

### 4.2 Exit codes

| Code | Meaning | What changed |
|---|---|---|
| 0 | Done. The completion marker is recorded (section 4.5), as the very last action. | As printed. |
| 1 | Usage: a missing connection string, an unknown argument beginning with `--` or an extra positional argument (section 4.1), `--verify-people` with another switch, an unusable `DEALERPLATFORM_MIGRATION_COMMAND_TIMEOUT_SECONDS`. | Nothing. |
| 2 | `--seed-dev` refused (`DEALERPLATFORM_ALLOW_DEV_SEED` not 1, or no usable key or ICU). | Nothing (checked first). |
| 3 | `--create-operator` refused (an invalid address or password, no usable key): nothing changed, checked first. **Or** the operator account could not be created after the migration (the address is taken, for example): the line ends `The database was migrated in full.`, and step (d) may have been applied in that run if `--remove-plain-people` was given. No completion marker is recorded by that run. | See the meaning. |
| 4 | A key that is needed cannot be used: the key-encryption key settings are missing or wrong, the vault cannot be reached, or ICU is missing. Raised when people need converting, when step (c) is to come on a database with people, when step (d) was asked for and is due, and by `--verify-people`. A wrong key-encryption key (none of the existing dealership keys unwraps: "is it another environment's key?") is exit 4 only where the backfill's pre-flight runs (people need converting, or step (c) to come); for `--verify-people` and before step (d) it is exit 5, with every dealership under "Dealerships whose keys do not unwrap". | Nothing. |
| 5 | Not complete; the run stopped where it was safe (below). | See below. |
| 6 | Anything else. The output gives the exception's types, the SQL error numbers and the stack trace, never a message (a SQL Server message can quote a duplicate key value). Examples: the SQL errors below, a lock timeout (1222), an online rebuild that gave up, a statement timeout, `Refusing to migrate to <migration>: migration <id> sorts after it and is already applied, ...` (nothing of that step applied: the migrator never migrates to a target below an applied migration, so it never runs a `Down`), and `Failed after the database was migrated in full: <types>` (the dev seed, the operator account or the completion marker failed after a complete migration; no marker recorded). | Each step is re-runnable: fix the cause and run again. |

A process stopped from outside (a pipeline timeout, a signal) ends with that signal's exit code, not 6, and records no completion marker.

Exit code 5 means one of:

- **The backfill is incomplete while step (c) is still to be applied**: collisions, addresses with no fingerprint, dealerships skipped
  (keys that do not unwrap, or the People lock busy three times), or the key-encryption key lost mid-run. Batches already committed stay;
  nothing of step (c) and nothing after the backfill (no account migration, no procedure, no policy, no grant) was applied.
- **Invitations step (c) could never resolve** (of no existing dealership, or of a person who is gone in a dealership with no people).
  Counted before anything changes; nothing was changed (section 6.2).
- **Step (d) was asked for and is due, and the verification before it is not clean.** Nothing was changed.
- **`--verify-people` found a problem.**

For a deploy pipeline: exit 5 fails the step although the application that was running keeps working. Before step (c) (the first two
cases) do not start the new build: it refuses to start anyway (section 4.5). Exit 5 before step (d) leaves the database at step (c), where
a build of this build starts normally.

SQL errors that reach the output as exit 6 (`SQL error <number>`):

| Error | Raised by | Meaning |
|---|---|---|
| 515 | `PeopleEncryptedRequired` (making the encrypted columns NOT NULL) | A person the backfill and guard 011 cannot see is not converted: a person of a dealership missing from `platform.Tenant` (section 6.3). Nothing of step (c) was applied. |
| 50160 | `011_people_conversion_guard.sql`, first in steps (c) and (d) | Some person is not fully converted (counts only). Nothing of the step was applied. |
| 50161 | `PeopleEncryptedRequired`'s Down only | Migrating down past step (c) refused: people share a plain address. The migrator never runs a Down (section 5.5). |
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
- A run that holds step (d) back on a database with people prints one line, `People data encryption step (d) (the plain name and address
  columns removed for good) and any later migration were not applied: ` followed by one of:
  - without the switch, step (c) complete at the start: `they need --remove-plain-people. Pass it only once no build that reads the
    plain columns runs on any instance (one that needs none serves, or every instance is stopped) and --verify-people is clean.`
  - without the switch, step (c) applied or completed by this run: `this run applied or completed step (c). Once no build that
    reads the plain columns runs on any instance (one that needs none serves, or every instance is stopped) and --verify-people is clean, run
    the migrator again with --remove-plain-people.`
  - with the switch, but step (c) not complete at the start: `--remove-plain-people was given, but when this run started step (c) was not
    applied in full with a completed migrator run recorded; this run completed it. Check every person with --verify-people, then run the
    migrator again with --remove-plain-people.`
- Step (d): first the whole `--verify-people` report; then `People audit rewrite: <n> dealership(s) visited; change-log rows given
  markers: <n> for Email, <n> for DisplayName, <n> for IdentityProviderSubject.`, `People audit rewrite: <n> change-log row(s) belong to no
  dealership in platform.Tenant and were not checked.` (section 8), and one `People data encryption step (d): <table> rebuilt online.` (or
  `rebuilt offline (this edition has no online rebuild).`) for `platform.User`, `platform.AuditLog` and `identity.Invite`.
- On success `Database migrated.`, then `Dev data seeded.` and `Operator account created.` when those were asked for. A failure after
  `Database migrated.` is on the error output (exit 3 or 6, section 4.2).

### 4.4 Read-only checks for an operator

All read only. Run with `sqlcmd -I` as the database owner (the migrator's login).

Where the database is. The first column reads the schema only; a "half applied" or "not complete" answer means a migrator run is still
needed (the migrator itself decides from the same facts, and from the completion marker):

```sql
SELECT CASE
         WHEN COL_LENGTH(N'platform.User', N'EmailEncrypted') IS NULL THEN N'before step (a)'
         WHEN COLUMNPROPERTY(OBJECT_ID(N'platform.[User]'), N'EmailFingerprint', 'AllowsNull') = 1 THEN N'step (a) or (b): step (c) not applied'
         WHEN ISNULL(COLUMNPROPERTY(OBJECT_ID(N'[identity].Invite'), N'EmailFingerprint', 'AllowsNull'), 1) <> 0
           THEN N'step (c) half applied (the account migration is missing): run the migrator'
         WHEN COL_LENGTH(N'platform.User', N'Email') IS NOT NULL THEN N'step (c) applied (see the marker below), step (d) not'
         WHEN COL_LENGTH(N'identity.Invite', N'Email') IS NOT NULL THEN N'step (d) half applied (the invitation half is missing): run the migrator'
         ELSE N'step (d) applied'
       END AS PeopleRolloutStep,
       CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128)) AS DatabaseCollation;
-- The completion marker (its table exists from migration MigratorRunMarker on; the dynamic SQL keeps the batch valid before it).
IF OBJECT_ID(N'platform.MigratorMarker', N'U') IS NULL
    SELECT N'no marker table yet' AS CompletionMarker;
ELSE
    EXEC (N'SELECT CASE WHEN EXISTS (SELECT 1 FROM platform.MigratorMarker WHERE Name = N''PeopleStepCRunCompleted'') THEN N''recorded''
                 ELSE N''not recorded: no run has completed with step (c) applied in full'' END AS CompletionMarker;');
SELECT MigrationId FROM dbo.__EFMigrationsHistory WHERE MigrationId LIKE N'%People%' OR MigrationId LIKE N'%MigratorRunMarker%'
UNION ALL
SELECT MigrationId FROM [identity].__AccountsMigrationsHistory WHERE MigrationId LIKE N'%IdentityInvite%';
SELECT COUNT(*) AS ModulesWithQuotedIdentifierOff FROM sys.sql_modules WHERE uses_quoted_identifier = 0;  -- expect 0
```

The third fact the migrator and the start-up check use, whether the superseded `[identity].usp_CreateInvite` refuses with 50162, is a
probe that executes the procedure inside a transaction it rolls back; it is not repeated here. The completion marker is written only after
that and everything else of a run succeeded, so "recorded" with step (c) applied means the last run that exited 0 had step (c) in full.

The size of the tables step (d) rebuilds:

```sql
SELECT OBJECT_SCHEMA_NAME(object_id) + N'.' + OBJECT_NAME(object_id) AS TableName,
       SUM(IIF(index_id IN (0, 1), row_count, 0)) AS TableRows,
       SUM(reserved_page_count) * 8 / 1024 AS ReservedMB
FROM sys.dm_db_partition_stats
WHERE object_id IN (OBJECT_ID(N'platform.[User]'), OBJECT_ID(N'platform.AuditLog'), OBJECT_ID(N'[identity].Invite'))
GROUP BY object_id;
```

What would block step (d)'s drop of the plain columns: statistics, indexes that use them as a key or an included column, and schema-bound
references (views, functions, constraints) to them. Expect only statistics with `AutoCreated = 1` and no other row (see section 5.4):

```sql
SELECT N'statistics' AS Kind, OBJECT_SCHEMA_NAME(s.object_id) + N'.' + OBJECT_NAME(s.object_id) AS TableName, c.name AS ColumnName,
       s.name AS ObjectName, s.auto_created AS AutoCreated
FROM sys.stats s
JOIN sys.stats_columns sc ON sc.object_id = s.object_id AND sc.stats_id = s.stats_id
JOIN sys.columns c ON c.object_id = sc.object_id AND c.column_id = sc.column_id
WHERE NOT EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = s.object_id AND i.index_id = s.stats_id)
  AND ((s.object_id = OBJECT_ID(N'platform.[User]') AND c.name IN (N'Email', N'DisplayName'))
       OR (s.object_id = OBJECT_ID(N'[identity].Invite') AND c.name = N'Email'))
UNION ALL
SELECT IIF(ic.is_included_column = 1, N'index (included column)', N'index (key column)'),
       OBJECT_SCHEMA_NAME(i.object_id) + N'.' + OBJECT_NAME(i.object_id), c.name, i.name, CAST(0 AS bit)
FROM sys.indexes i
JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE (i.object_id = OBJECT_ID(N'platform.[User]') AND c.name IN (N'Email', N'DisplayName'))
   OR (i.object_id = OBJECT_ID(N'[identity].Invite') AND c.name = N'Email')
UNION ALL
SELECT N'schema-bound reference', OBJECT_SCHEMA_NAME(d.referenced_id) + N'.' + OBJECT_NAME(d.referenced_id), c.name,
       OBJECT_SCHEMA_NAME(d.referencing_id) + N'.' + OBJECT_NAME(d.referencing_id), CAST(0 AS bit)
FROM sys.sql_expression_dependencies d
JOIN sys.columns c ON c.object_id = d.referenced_id AND c.column_id = d.referenced_minor_id
WHERE d.is_schema_bound_reference = 1
  AND ((d.referenced_id = OBJECT_ID(N'platform.[User]') AND c.name IN (N'Email', N'DisplayName'))
       OR (d.referenced_id = OBJECT_ID(N'[identity].Invite') AND c.name = N'Email'));
```

The query that lists every dealership's key versions is in [azure-key-vault.md](azure-key-vault.md); the one for invitations step (c)
cannot resolve is in section 6.2.

### 4.5 The start-up check

The API and the Workers of a Task 7 build or later refuse to start unless step (c) is applied in full and a migrator run has completed:
`platform.User.EmailFingerprint` is NOT NULL, the plain `Email` has its empty default or is gone (step (d)), the superseded
`[identity].usp_CreateInvite` answers 50162 (a probe inside a transaction that is rolled back, with a random person id), and, in builds of
this build or later, the completion marker `PeopleStepCRunCompleted` is in `platform.MigratorMarker`. The probe proves only that one of
the run's procedures was re-applied; the marker proves that **some** run finished: the migrator writes it as the very last action of a run
that exits 0, after every migration, every procedure, the policy rebuild and the grants. A run that died anywhere (in a later procedure, in
the policy rebuild, in the grants, or after them in the dev seed or the operator account) records no marker. **The marker is never
removed.** So until the first run completes, the new build does not start on what a failed run left; but once one run has completed, a
later run that dies leaves that earlier marker in place: the hosts can start on what it left, and a run with `--remove-plain-people` applies
step (d) if step (c) is applied in full and the verification is clean (section 5.4). After a failed run, finish it with a run without the
switch before passing the switch. A database that was already at step (c) or (d) before this build gets its marker from this build's first
successful run.

The refusal says: "The database is not at rollout step (c) of people data encryption (migration PeopleEncryptedRequired, the account
migration IdentityInviteFingerprintRequired or the procedures of that run are not applied, or no migrator run has completed since): ...
Run the migrator for this build first." and names no person. When it passes, each host logs `The database is at rollout step (c) of people
data encryption.` (also at step (d)). The check runs in every environment except `Test`.

Before it, both processes check that the database has every migration of their build: see
[Start-up check and health checks](crm-intake.md#9-start-up-check-and-health-checks). While the database cannot be reached, this check waits
with that one instead of ending the process.

## 5. Rollout, step by step

Production is roll-forward only: the schema never goes back (section 5.5). Run `--verify-people` before and after each step and keep the
output. The steps are migrations; which build applies them depends on what is merged, so each step below says what a run does, whatever the
build.

**A build that checks its migrations at start-up does not start before step (d) is applied** (section 4.5; every build that contains the
migration `MigrationHistoryReader`, called **a checking build** below). Step (d) and the migrations after it belong to that build, so while the
migrator holds them back the build finds them missing, names them and refuses. On a database with people, finish step (d) first, in one of
these two orders (30 Dec 2026):

1. **An earlier build serves meanwhile.** A Task 7 build or later that is not a checking build serves on every instance at step (c). It must
   need none of the migrations that are held back: a build that contains `ShowroomOpenVisitIndex` or a later migration fails on the Showroom
   while it waits. Then run the migrator of the checking build with `--remove-plain-people` (section 5.4), and deploy the checking build.
2. **Nothing serves meanwhile.** Stop every instance of the API and the Workers. Run the migrator of the checking build without the switch
   (steps (a) to (c), exit 0), then `--verify-people`, then the migrator with `--remove-plain-people` (section 5.4). Then start the checking
   build. Plan the outage for both runs and the table rebuilds. Rehearse both runs and `--verify-people` on a copy of the database first,
   and keep a build ready that can serve at step (c): a Task 7 build or later that is not a checking build and needs none of the migrations
   held back. After the first run the build that served before may be unable to come back (section 5.3), and if `--verify-people` is not clean, or the second run refuses (exit 4 or
   5), the checking build does not start either. That build then serves, as in order 1, while the people's data is put right (section 6).

**A database with no people** (a new environment; `platform.User` has no row at all, of any dealership, listed in `platform.Tenant` or
not): one migrator run of a build containing every step applies all four, with no key needed for people and no switch.

**A database with people.** Deploys do not overlap, and **the build that was serving is stopped (or receives no People writes: no
invitation, rename or "create dealer") from the start of the migrator run that applies step (c) until a Task 7 build or later serves on
every instance.** The reason: the run's backfill visits each dealership and step (c) follows seconds to minutes later; a rename made through
an older build after the backfill visited that dealership changes only the plain column, which from step (c) on is never read again, so
the new build shows the old name and step (d) drops the new one. Two paths:

- **Through the Tasks 1 to 6 build** (the plan's order): deploy it on every instance first (its migrator converts everyone; it writes both
  the plain and the encrypted values, so the rule above is not needed for it); then deploy this build. Application rollback stays possible
  to the Tasks 1 to 6 build until step (d) (section 5.3). With a checking build, go on by order 1 or 2 above: it starts only after step (d).
- **Straight to this build** from an older build: allowed only with the older build stopped as above. With a checking build that is order 2
  above: it stays stopped until step (d) is applied. This path has **no application
  rollback** after its first run: the only previous build is older than the Tasks 1 to 6 build, which section 5.3 calls not safe.

Either way, this build's first run converts everyone (or repairs drifted rows), applies step (c), holds step (d) back with its line and
exits 0. Step (d) then waits until the operator runs the migrator with `--remove-plain-people` (section 5.4); no retry, re-run,
`--create-operator` or `--seed-dev` without the switch ever starts it (a run without the switch only finishes the account half of a step
(d) whose platform half a run with the switch already recorded: section 5.4). People who belong to a dealership missing from
`platform.Tenant` count as people here too (section 6.3).

**Held-back migrations.** Until step (d) is applied on a database with people, every run without the switch also holds back **every later
migration of both chains** (platform and account) whose id sorts after the step (d) migrations, and says so in its line ("and any later
migration"). A checking build then refuses to start and names every migration that was held back; an older build that needs one of them starts
without it and fails on the requests that use it. So on such a database, apply step (d) before starting a build that adds migrations: run
that build's migrator with `--remove-plain-people` once section 5.4's precondition holds.

### 5.1 Step (a): migration `PeopleEncryptedColumns`

- **Does:** adds the nullable encrypted columns and the filtered fingerprint index to `platform.User`, `platform.TenantFingerprintKey`,
  `identity.Invite.EmailFingerprint`, and the successor procedures `usp_CreateInviteV2`, `usp_AcceptInviteLinkV2`, `usp_CreateTenantV2`.
- **Key:** not needed for this step.
- **Verify:** before it, `--verify-people` says `The encrypted people columns do not exist yet: <n> people in <n> dealerships are not
  converted.` (exit 5, expected, no verdict line); after it, everyone is listed as not converted (exit 5, expected) until step (b).
- **Application rollback:** any older build runs on this schema.

### 5.2 Step (b): the backfill

- **Does:** on every migrator run until step (c) is applied, converts every person of every dealership (Closed ones too), dealership by
  dealership, in batches of 200 under the dealership's People lock (the lock the application's People writes take; 30 s wait, 3 tries).
  Missing data and fingerprint keys are created first, and every data key the converted people name (retired ones included) is unwrapped,
  all outside the lock. `UpdatedAt` is not touched and no change-log row is written: the migrator output is the record. While the plain
  columns are the truth, a converted row whose name or address differs from them (an older build renamed the person in the plain column
  only), does not decrypt or has a wrong fingerprint is written again from them ("repaired"). Every such run reads every person: 9.4 s for
  360 people in 304 dealerships on a development machine.
- **Key:** required (exit 4 without it, nothing changed). Before converting, every existing dealership key is unwrapped once: if none
  unwraps the key-encryption key is the wrong one (exit 4); a dealership whose keys do not unwrap is skipped (exit 5).
- **Verify after:** `People verification: clean.`, exit 0.
- **Problems:** collisions and addresses without a fingerprint (section 6.1); people of a dealership missing from `platform.Tenant`
  (section 6.3); an interrupted run is finished by the next one.
- **Application rollback:** to the Task 1 build or older is safe; people it creates or renames are converted or repaired by the next run.

### 5.3 Step (c): migrations `PeopleEncryptedRequired` and `IdentityInviteFingerprintRequired`

- **Precondition:** `--verify-people` clean; the Tasks 1 to 6 build on every instance, or the older build stopped (section 5).
- **Key:** required for the run that applies it on a database with people (exit 4 without it, nothing of step (c) applied): that run
  checks every converted person against the plain columns first, the last moment they are the truth.
- **Does, in one run:**
  1. Before anything changes: counts the invitations step (c) could never resolve; any found: exit 5, nothing changed (section 6.2).
  2. The backfill (5.2); if anyone is left unconverted: exit 5, the run stops there.
  3. `PeopleEncryptedRequired`: the guard (50160), then the four encrypted columns NOT NULL, the plain unique index dropped, the fingerprint
     index unique without filter, the plain columns given an empty default.
  4. `IdentityInviteFingerprintRequired`: every used invitation, and every unused one whose address is still the person's, gets the
     person's fingerprint; unused invitations whose address no longer matches the person's, and invitations whose person is gone, are
     deleted (they could never be accepted); prints the three counts. Then the fingerprint becomes required. Then the platform migrations
     before step (d) (`MigratorRunMarker`, the marker's table, and, in a checking build, `MigrationHistoryReader`).
  5. The procedures are re-applied (the three superseded ones refuse with 50162), the policies rebuilt, the grants applied.
  6. Step (d) is held back, with its line; the completion marker is recorded; exit 0. A checking build does not start yet: go on with step
     (d) (section 5.4). A Task 7 build or later that is not a checking build may serve at this point.
- **A run that dies part way** (between the platform and the account migration, in the procedures, the policy rebuild or the grants, or
  after them) leaves step (c) half applied or not completed: no completion marker is recorded by it, the new build refuses to start, the
  build that was serving keeps working on what is there, and the next migrator run (with or without the switch) completes step (c), holds
  step (d) back again and records the marker.
- **Verify after:** clean, with `Rollout step (c) is applied: decrypted values are not compared with the plain columns.`
- **What dealers notice:** section 9.
- **Application rollback:**
  - To the Tasks 1 to 6 build: expected to be safe, **but this was established by reading the code in the Task 7 review only, never run.**
    That build reads the encrypted columns and writes plain copies again for the people it creates or renames, until step (d). Its own
    migrator then exits 5 on every run (people created after the switch have empty plain addresses) and re-applies that build's procedure
    bodies (working `usp_CreateInvite`, `usp_AcceptInviteLink`, `usp_CreateTenant`). So before starting a newer build again, run the newer
    build's migrator again: the newer build's start-up check refuses to start until it has. While the Tasks 1 to 6 build serves, a lost
    fingerprint key row is replaced silently by it (that build creates a new key on the next invitation): see section 7.3.
  - To anything older than the Tasks 1 to 6 build: not safe. Its new people fail (the required encrypted columns stay empty), and a rename
    it makes succeeds in the plain column only and is lost at step (d).
- **A held-back run and the previous build:** any run of a Task 8 build or later installs the newer `platform.usp_CreateTenantV2`, which no
  longer takes the plain administrator name and address. A Tasks 1 to 6 build still passes them, so its "create dealer" then fails (SQL
  error 8144) until a Task 7 build or later serves. Reading and writing people keeps working.

### 5.4 Step (d): migrations `PeoplePlaintextRemoved` and `IdentityInvitePlaintextRemoved`

- **When:** only a run given `--remove-plain-people` applies it on a database with people, and only when all of these hold **at the start
  of that run**: (1) the switch is on the command line; (2) the completion marker is recorded, that is an earlier run exited 0 with step
  (c) applied in full; (3) step (c) is applied in full (the platform migration, the account migration, and the superseded
  `usp_CreateInvite` answering 50162); (4) the read-only verification of every person with the key is clean. Otherwise: without the switch,
  or without (2) or (3), the run applies everything up to step (c), holds step (d) and every later migration back, prints its line and
  exits 0; when (4) fails it exits 4 (the key cannot be used) or 5 (not clean), nothing changed. A database with no people (no row at all
  in `platform.User`: people of a dealership missing from `platform.Tenant` count, section 6.3) is not gated. The completion marker of (2)
  is never removed, so after the first completed run it is there even when a later run died (section 4.5): after a failed run, finish it
  with a run without the switch before passing the switch.
- **Precondition for passing the switch:** no build older than Task 7 is running on any instance: either a Task 7 build or later serves on
  every instance, or every instance is stopped (orders 1 and 2 at the start of section 5). An older build reads the plain columns: every
  query of a person would fail until the new build is up, and the older build could never come back. A checking build cannot serve before
  this run. For application rollback after
  step (d), the step (c) start-up fix (204b279) or later; `--verify-people` clean; the size of `platform.AuditLog` known and rehearsed
  (below); no index and no schema-bound reference on the plain columns, and no statistics on them except those SQL Server created by itself
  (`AutoCreated = 1`), by the query in section 4.4: any other makes the drop fail (SQL error 5074 or 4922, exit 6, nothing lost; remove it
  and run again). Automatic tuning can create such indexes.
- **Does:** first the read-only verification. Then, not as one transaction:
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

  Each statement may run for up to 7200 s by default. A run that fails before `PeoplePlaintextRemoved` is recorded is finished by the next
  run with the switch (a run without it holds step (d) back); EF Core records a migration only at its end, so that run starts the migration
  over, both rebuilds included, and verifies every person again first. Once `PeoplePlaintextRemoved` is recorded and
  `IdentityInvitePlaintextRemoved` is not (a run that failed in item 6), the next run, with or without the switch, applies the account half
  and does not verify first: the platform half is already applied and nothing of the operator's decision is left to make. Rehearse the run
  on a copy of the production database first: the `platform.AuditLog` rebuild's duration has not been measured at production size. If the
  rehearsal shows a statement needs longer than 7200 s, set `DEALERPLATFORM_MIGRATION_COMMAND_TIMEOUT_SECONDS` higher (or 0 for no limit)
  for that run; the rewrite converges over repeated runs, the rebuilds do not. On a development database the whole run took 11.9 s for 392
  people in 330 dealerships.
- **Verify after:** clean, with `Rollout step (d) is applied: the plain columns are gone.` Then a checking build starts, and logs `The database
  has all <n> migrations of this build.`
- **Application rollback:** only to a build containing the step (c) start-up fix (204b279) or later: its start-up check accepts a database
  without the plain `Email` column; db48156 without it refuses to start. Never older. Nothing brings the plain values back.

### 5.5 Never migrate down

The migrator never runs a `Down`: it refuses (exit 6) to migrate to a target below an applied migration. Never run a `Down` by hand (`dotnet
ef database update <older migration>` or a script) on a database a Task 7 build or later has written, and in particular never after
`--remove-plain-people` has been used: the `Down` of step (d) adds empty plain columns, the `Down` of step (c) makes them "the truth" again,
and the next migrator run would then repair every person renamed since back to the stale plain name, or stop with exit 5 on the people
created since (they have no plain address). `PeopleEncryptedRequired`'s Down also refuses (50161) when people share a plain address.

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
security), then run the migrator again. The template checks again, inside its transaction, that the id is one the list would name (no such
dealership, or a dealership with no person), and refuses otherwise:

```sql
SET XACT_ABORT ON;
SET NOCOUNT ON;
DECLARE @Dealership uniqueidentifier = '<dealership id from the list>';
DECLARE @Exists bit = 0, @HasPeople bit = 0;
BEGIN TRANSACTION;
CREATE USER [dp_runbook_tenant_check] WITHOUT LOGIN;
ALTER ROLE dp_platform ADD MEMBER [dp_runbook_tenant_check];
EXECUTE AS USER = N'dp_runbook_tenant_check';
SET @Exists = IIF(EXISTS (SELECT 1 FROM platform.Tenant WHERE Id = @Dealership), 1, 0);
REVERT;
ALTER ROLE dp_platform DROP MEMBER [dp_runbook_tenant_check];
DROP USER [dp_runbook_tenant_check];
EXEC sys.sp_set_session_context @key = N'TenantId', @value = @Dealership;
SET @HasPeople = IIF(EXISTS (SELECT 1 FROM platform.[User] WHERE TenantId = @Dealership), 1, 0);
EXEC sys.sp_set_session_context @key = N'TenantId', @value = NULL;
IF @Exists = 1 AND @HasPeople = 1
    THROW 50000, N'This dealership exists and has people: step (c) resolves its invitations itself. Nothing was deleted.', 1;
DELETE [identity].Invite WHERE TenantId = @Dealership AND EmailFingerprint IS NULL;
SELECT @@ROWCOUNT AS Deleted;
COMMIT TRANSACTION;
```

Step (c) itself also deletes, and counts in its output, unused invitations whose address no longer matches the person's (an address
changed by hand) and invitations whose person is gone in a dealership that has people.

### 6.3 People of a dealership missing from `platform.Tenant`

`platform.User` has no foreign key to `platform.Tenant`. Row-level security hides a person whose dealership is not listed there from every
session, so the backfill, guard 011 and the verification cannot see them. Nothing in the product deletes a dealership, so this needs a
damaged or hand-made database. `--verify-people` counts such people (`People of no dealership in platform.Tenant (row-level security hides
them from every session, so nothing here checked them): <n>.`, from the table's total in `sys.dm_db_partition_stats` against the people of
every listed dealership, read before and after the visit, whether or not any other person is visible) and is then not clean. The migrator
treats such a database as a database with people (it reads the same table total), even when every person in it is such a person: step (c)
needs the key, step (d) is held back without the switch, and a run with the switch that meets section 5.4's other conditions fails the
verification before it, so step (d) is refused (exit 5, nothing changed). Before step (c) such an unconverted person makes step (c) fail
with SQL error 515 (exit 6, nothing of step (c) applied).

What to do: find the dealership id. Row-level security hides it too, so it must come from elsewhere: a backup of `platform.Tenant`, or the
application's logs and tickets, which name dealership ids. (A database owner could switch the tenant policy off for a look-up; this guide
does not prescribe it.) Then either restore the dealership's `platform.Tenant` row (the migrator then converts and verifies its people like
any other) or, with the dealership's agreement, delete its people with the dealership id in `SESSION_CONTEXT`. Run `--verify-people` again; expect the count to be 0. A count that appears only while the application is busy and is
gone on a second run is a person created during the count: run it again when idle.

## 7. Key outage and key loss

### 7.1 The key-encryption key cannot be reached

Nothing is lost. Keys already unwrapped keep working in each process for up to 10 minutes. A request that needs a key that is not cached
answers 503 `service-unavailable` ("The service is temporarily unavailable.", "Try again in a moment.") and logs one Error line with the
exception type only. Once a data-key unwrap has failed that way, the process answers at once, without asking the vault, for the next 10
seconds, **per key-encryption key version** (the version that wrapped the key being unwrapped; one entry for wrapping new keys): so a
vault that has recovered can still mean up to 10 s of 503s for the dealerships under that version, and a dealership under another version
is not affected. After the 10 seconds, while the failure is remembered, one request at a time asks the vault again; every other request
that needs that version answers 503 at once until that one returns (a success forgets the failure). So once a failure is known, a long
outage blocks one thread per version and process, not one per dealership; the requests that arrive together before the first failure is
known still ask the vault, one call per dealership and key. Fingerprint keys have no such window: each address check asks the vault again.

What degrades instead of failing: `/api/me` (the page header shows "Name unavailable" and no address, with one Warning line) and the staff
console's dealer page (`GET /ops/tenants/{id}`: the administrators waiting to join are listed by id as "Name unavailable", with one Warning
line). A change of the up queue reads its names before it opens its transaction (so no vault round trip happens while the queue is locked),
so during an outage it is refused (503) and nothing changes.
The migrator exits 4.

### 7.2 A data key row lost, or its wrapped key altered

That dealership's names and addresses written under that key cannot be read. Lists show "Name unavailable" for those people; an email to one
of them is reported as not sent (and a "Send again" to them uses up none of the dealership's hourly invitations); a customer message that
uses a salesperson field of one of them is refused; renaming one answers 503. Screens that show names only (chat, History, the staff
console's lists, the CRM) decrypt the name only, so a person whose address alone is damaged keeps their name there. Sign-in is not affected:
sign-in accounts hold their own protected address. Each process remembers such a key as unusable for 10 seconds (no key-store round trip in
that time) and logs the unreadable people of a dealership (ids and a count) at most once per 10 minutes for the same set and the same kind
of read (names only, or whole people): up to two lines per dealership and process in 10 minutes. `--verify-people` lists the people as "Does
not decrypt" or the dealership under "Dealerships whose keys do not unwrap". To recover, restore the row from a backup (for example a
point-in-time restore to a new database, then copy the dealership's `platform.TenantDataKey` row back, with the dealership in
`SESSION_CONTEXT`); each process reads it again within 10 seconds.

### 7.3 A fingerprint key row lost

Invitations of that dealership (the dealer's and staff's) answer 503 and no new key is created (the creator itself refuses a new key for a
dealership whose people have fingerprints); pending invitations of the dealership cannot be accepted (the link is reported as expired or
used); renames still work. Before step (c) the backfill skips such a dealership (`skipped, its keys do not unwrap`, exit 5) rather than
create a new key. Restore the row from a backup as in 7.2.

Not protected while the Tasks 1 to 6 build serves (an application rollback during step (c), section 5.3): that build creates a new
fingerprint key on the next invitation of such a dealership, silently, and every existing address of the dealership then looks free.
Undoing that needs the tool of the next paragraph, which does not exist: do not roll back to that build while a fingerprint key row is
missing.

Creating a new fingerprint key instead means recomputing, under the dealership's People lock, the fingerprint of every person of the
dealership (decrypting each address with the data key) and of each of its invitations, in one transaction. No tool for this exists, and
none is needed today: build it before a fingerprint key ever has to be replaced or rotated.

### 7.4 A key-encryption key version disabled or deleted

Everything wrapped under that version stops working: the data keys and fingerprint keys of the dealerships it wrapped (others keep
working, section 7.1), and, if it is the version that protects it, the ASP.NET Core Data Protection key ring, which protects sign-in
cookies and the sign-in accounts' personal-data key, so sign-in fails too. Key Vault answers a disabled version with a refusal that the
application treats as "cannot be reached" (503, as in 7.1, for those dealerships only), a deleted one as an unusable key (7.2). Recover
the version (Key Vault soft-delete and purge protection: [azure-key-vault.md](azure-key-vault.md)) and never disable or delete a version
while anything references it; the query there lists the versions in use, fingerprint keys included.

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
  cannot see them; step (d) prints their number (all kinds of rows, not only a person's). The number is an upper bound: the rows of every
  listed dealership are counted first and the table's total (`sys.dm_db_partition_stats`, which also counts rows not yet committed) last,
  so change-log rows the running application writes meanwhile raise it. Nothing in the product deletes a dealership. If the number is not
  0, count again when the application is idle: run the batch `PeopleStepDSql.OutsideEveryDealership` from the code with `sqlcmd -I` (it
  creates and drops a temporary login-less user in its own transaction and otherwise only reads; it prints the same line). A number
  that stays above 0 means such rows exist; they may hold plain values of people of that dealership (section 6.3 explains how to find and
  restore or remove the dealership).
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
- **"Create dealer" checks the first administrator's address like an invitation does.** An address an invitation refuses (longer than the
  sign-in limit, with a display name or inner spaces, hidden characters, or one of the compatibility characters of section 6.1) is now
  refused there too, with the same "required" message as before.
- **Name order.** The staff console lists a dealership's people in the application's order: names with a hyphen or an apostrophe, and
  names that differ only in case, can move (Ann-Marie before Anna, O'Brien before Oakley, upper case first). The dealer's People page sorts
  in the browser, as before.
- **"Name unavailable"** where a person's name cannot be decrypted (section 7.2), and 503 answers during a key-encryption key outage
  (section 7.1).

## 10. What was never verified

- **Azure SQL Database itself.** Every run was on the SQL Server 2022 container. The statements used (online `ALTER TABLE ... REBUILD`
  with `WAIT_AT_LOW_PRIORITY` on tables with large-object columns, `CREATE USER WITHOUT LOGIN` and `EXECUTE AS USER` inside a transaction,
  `SET LOCK_TIMEOUT`, `OPENJSON`, `sys.dm_db_partition_stats` for the migrator's login) are documented as supported there; whether an
  online rebuild there rewrites every large-object page, and how long the persistent version store keeps the old versions of rewritten
  rows, was not seen.
- **A live Key Vault.** Tests use an offline fake; the live test runs only when configured. That Key Vault answers an unwrap under a
  disabled version with 403 (section 7.4) is taken from the provider's documented mapping.
- **More than one instance.** Key caches, the 10 s window, the probe and the People lock were tested in one process.
- **Durations at production size.** The `platform.AuditLog` rewrite and rebuild against the statement timeout (rehearse on a production
  copy); the schema-lock waits of step (c)'s column changes and of step (d)'s drops and rebuilds under live traffic; the backfill for
  hundreds of dealerships from a distant runner (estimated minutes); a key-vault round trip under a dealership's People lock during the
  backfill when a key's cache expires between batches (every key is unwrapped before the lock is taken, and cached for 10 minutes).
- **Production logins.** That the production API and Workers logins hold EXECUTE on `[identity].usp_CreateInvite` and SELECT on
  `platform.MigratorMarker` and can read the metadata the start-up check reads (`dp_app` does on the development stack).
- **Statistics, indexes or schema-bound objects on the plain columns** created in production by hand or by automatic tuning (section 5.4).
- **Rolling back to the Tasks 1 to 6 build at step (c)** (section 5.3): established by reading the code, never run.
