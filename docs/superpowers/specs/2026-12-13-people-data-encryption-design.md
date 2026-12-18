# Encrypting people's names and addresses: design

13 Dec 2026. Status: the owner chose "name and address columns as well" and then "go with your picks"; every numbered call is the
author's and can be overruled. Built after `2026-12-13-account-recovery-design.md`, as its own plan.

## 1. Intent

Someone who obtains a copy of the database, a backup or the change log should not learn the names and email addresses of a
dealership's people. One dealership's key must not read another's.

## 2. What exists today

- `platform.User.Email` and `DisplayName` are plain text. The database depends on that: a unique index on (TenantId, Email); the
  invitation procedures (`usp_CreateInvite` copies the address into `identity.Invite.Email`; `usp_AcceptInviteLink` matches it;
  `usp_CreateTenant` inserts the first administrator); and `ORDER BY DisplayName` in several queries.
- About twenty code files read a person's name or address: People, chat, History, the staff console, and CRM code that shows who
  did something.
- The change log (`platform.AuditLog`) copies name, address and the sign-in account's subject id into its JSON for every insert or
  update of a person.
- `identity.Invite.Email` is plain text.
- Sign-in accounts (`identity.Account`) are already protected at rest with a platform key.
- Field encryption exists: per-dealership data keys wrapped by a key in the vault (`IFieldEncryptor`, AES-256-GCM, bound to
  tenant, column and row), used for social security numbers, dates of birth and credit data.
- Some log lines pair a person's id with their mail domain.

## 3. Goals, non-goals, anti-goals

Goals: name and address of every dealership person encrypted at rest under the dealership's key; the change log and pending
invitations hold no plain copy; no duplicate address within a dealership, still enforced by the database; every screen behaves as
before; an upgrade converts existing data without a moment where it is unreadable; logs carry no part of an address.

Non-goals: CRM customer names, emails and phones (a separate project, to be designed before the CRM screens are built on them);
staff (operator) accounts, already protected; encrypting role names, store names or ids; hiding data from someone who holds the
keys or from the running application.

Anti-goals: a second key system; search or sorting that silently returns wrong results; a migration that cannot be re-run after a
failure; plain text left behind in old columns, old audit rows or old invitations.

## 4. Approaches considered

1. **Application-level encryption with the dealership's data key plus a keyed fingerprint of the address (chosen).** Reuses the
   existing mechanism and key hierarchy; per-dealership separation; the database can still enforce uniqueness on the fingerprint.
   Costs: names are sorted and filtered in the application; every reader goes through one lookup service.
2. Deterministic encryption under one platform key (as sign-in accounts use). Less code, but no per-dealership separation and equal
   values are visibly equal.
3. SQL Server Always Encrypted. A second key system for operators, a poor fit with the stored procedures and the test setup.

## 5. Calls

- **E1. Columns.** `platform.User` gains `EmailEncrypted`, `DisplayNameEncrypted` (varbinary), `EncryptionKeyId`, and
  `EmailFingerprint` (binary(32)). The plain `Email` and `DisplayName` columns are removed at the end of the rollout.
- **E2. Fingerprint.** HMAC-SHA256 of the address after the same normalisation the uniqueness rule uses today (trimmed, upper
  case, invariant), keyed with a per-dealership fingerprint key derived from the dealership's data key hierarchy (not the
  encryption key itself). Unique index on (TenantId, EmailFingerprint). Fingerprints do not rotate with data keys; rotating the
  fingerprint key is a documented maintenance procedure.
- **E3. One reader.** A `PeopleDirectory` service is the only code that decrypts: `NameOf(userId)`, `NamesOf(ids)`,
  `PersonOf(userId)`, `FindByAddress(tenant, address)`. It caches per request. Every existing reader is moved to it; a config test
  forbids reading the encrypted columns anywhere else.
- **E4. Sorting and filtering by name** happen in the application after decryption (People list, chat colleagues, staff lists).
  Lists of people are per dealership and unpaged today; a paged, name-sorted list across many people is out of scope and noted.
- **E5. Invitations.** `identity.Invite.Email` is replaced by `EmailFingerprint`; acceptance compares the fingerprint of the
  account's address with the invitation's. The procedures take the fingerprint as a parameter and never see an address. The address
  for the invitation email is decrypted by the application just before sending.
- **E6. Creating a dealer.** `usp_CreateTenant` receives the first administrator's encrypted name and address and fingerprint
  from the application; the dealership's data key is created first.
- **E7. Change log.** The audit interceptor never writes `Email`, `DisplayName` or `IdentityProviderSubject` values for a person:
  it writes the same value-free markers it uses for social security digits (set, changed, cleared). Existing audit rows are
  rewritten by the migration to those markers. (Markers, not ciphertext: the change log needs to show that a value changed, not
  what it was; the current value is always in the row.)
- **E8. Logs.** No log line carries any part of an address, including the mail domain.
- **E9. Rollout in four steps,** each its own migration or release step and safe to re-run: (a) add the new columns and the
  fingerprint index (nullable, filtered); (b) backfill by the migrator, dealership by dealership, in batches; (c) switch all
  readers and writers to the new columns and make them required; (d) drop the plain columns, rewrite old audit rows and old
  invitations. Steps (c) and (d) refuse to run if any row is not backfilled.
- **E10. Keys.** The migrator needs the key-encryption key to backfill; this is documented as a go-live requirement. A dealership
  without a data key gets one during backfill.
- **E11. Performance.** Decryption is per request and cached; lists decrypt in one batch. A stated budget: listing 200 people adds
  under 50 ms on the test machine, checked by a test.
- **E12. What an operator can still see.** The staff console keeps showing names where it does today (through the directory).
  Nothing about who may see what changes; this is protection at rest.

## 6. Left to the builder

Exact derivation of the fingerprint key; batch sizes; how the directory is registered for API and Workers; test names. Existing
conventions bind (frozen SQL never edited: procedures change through new repeatable versions and migrations).

## 7. Known limits after this round

CRM customer contact data is still plain text. A database administrator who also holds the vault key can read everything.
Fingerprints let someone with database access test whether a guessed address exists only if they also hold the fingerprint key.
Name search is exact-substring in the application, not indexed.

## 8. As built (18 Dec 2026)

Built by the plan `docs/superpowers/plans/2026-12-14-people-data-encryption.md` (Tasks 1 to 9, decisions D1 to D15). The operator's
runbook is `docs/operations/people-data-encryption.md`. Where the build differs from the calls above or from the plan's decisions:

- **E1, D1.** `IdentityProviderSubject` is not encrypted; the change log holds markers for it. `identity.Account` (every person's sign-in
  address, protected deterministically under the platform's personal-data key ring) is unchanged.
- **E2, D2, D3.** The fingerprint key is a random key per dealership in `platform.TenantFingerprintKey`, wrapped by the key-encryption
  key; normalisation is Trim, Unicode form C, `ToUpperInvariant`. No tool rotates or replaces a fingerprint key (the runbook says what one
  must do). Hosts without ICU are refused (API and Workers at start-up, the migrator with exit code 4).
- **E3.** Besides the people core, `AuditSettings.cs` names the encrypted columns (to map them to audit markers) and reads no value.
- **E5.** Step (c) fills invitation fingerprints (D11) and deletes invitations that could never be accepted: those whose person is gone,
  and unused ones whose address no longer matches the person's. Invitations step (c) could never resolve stop the migrator before anything
  changes (exit code 5).
- **E7.** After step (c) the audit interceptor maps `EmailFingerprint` to `Email` and `DisplayNameEncrypted` to `DisplayName`, as markers.
  The rewrite of old rows (step (d)) cannot see rows of a dealership missing from `platform.Tenant` (row-level security); it prints their
  number.
- **E9.** On a database with people, step (d) is applied only when, at the start of a migrator run, the operator passed
  `--remove-plain-people`, a completion marker is recorded (`platform.MigratorMarker`, written as the very last action of an earlier run
  that exited 0 with step (c) applied in full), step (c) is applied in full (the platform migration, the account migration, and the
  superseded `usp_CreateInvite` refusing), and the read-only verification of every person with the key is clean (final review, 18 Dec 2026,
  replacing "the next run applies step (d)"). Otherwise the run holds step (d) and every later migration of both chains back, names the
  switch and succeeds; `--create-operator` and `--seed-dev` migrate under the same rule. A database without people goes through in one run.
  The run that applies step (c) on a database with people needs a usable key (its drift check is the last comparison with the plain
  columns). The migrator never migrates to a target below an applied migration, so it never runs a `Down`. D12: three tables are rebuilt
  (`platform.User`, `platform.AuditLog`, `identity.Invite`), online where the engine allows it, each by its own command. The plain columns
  are dropped with a 3 s lock timeout per attempt, five attempts.
- **E10.** The migrator also needs the key-encryption key for `--verify-people`, for the run that applies step (c) on a database with people,
  and for the run that applies step (d). Exit codes: 4 (key unusable, nothing changed), 5 (incomplete or not clean; where it stops is safe;
  the verification also counts people of a dealership missing from `platform.Tenant`), 6 (any other failure, printed without its message).
  A collation other than `SQL_Latin1_General_CP1_CI_AS` is a warning only. The migrations' statement timeout is a setting
  (`DEALERPLATFORM_MIGRATION_COMMAND_TIMEOUT_SECONDS`, default 7200 s). SQL
  errors 50160 (not converted), 50161 (Down refused), 50162 (superseded procedures), 50163 and 50164 (step (d) out of order).
- **Start-up check (not in the design).** From step (c) on, the API and the Workers refuse to start on a database where step (c) is not
  applied in full or no migrator run has completed since (the completion marker; `dp_app` may read it, never write it).
- **Decrypt failures (D10).** A row that does not decrypt shows "Name unavailable"; an email to that person is reported as not sent; a
  customer message using that salesperson's fields is refused. An unreachable key-encryption key answers 503, except `/api/me`, which shows
  "Name unavailable" instead (so a vault outage does not lock every dealer out), and so does the staff console's dealer page for the
  administrators waiting to join. After one such failure a process answers at once for 10 seconds for data keys under that key-encryption
  key version (not for fingerprint keys), then lets one request at a time ask again. A data key that does not work is remembered for 10
  seconds too. Screens that show names decrypt the name only.
- **E4, D13.** Names are ordered by invariant culture ignoring case, then ordinal, then id: names with a hyphen or an apostrophe, and names
  differing only in case, sort differently from the old SQL order (recorded in `NameOrderVectorTests`); the dealer's People page sorts in the
  browser.
- **E11.** Listing 200 people decrypts in a median of about 1.3 ms on the test machine (limit 50 ms).

Recorded accepted differences between the old rule (the unique index under `SQL_Latin1_General_CP1_CI_AS`) and the fingerprint
(`AcceptedDifferences` in `PeopleFingerprintTests`, vectors in `AddressIndexVectors`):

| Pair | Old index | Fingerprint |
|---|---|---|
| surrounding spaces | different | same |
| full-width and ordinary Latin letters | same | different |
| sharp s and ss | same | different |
| micro sign and Greek mu | different | same |
| long s and s | different | same |
| Kelvin sign and K | different | same |
| Ohm sign and Greek capital omega | different | same |
| CJK compatibility ideograph and its unified ideograph | different | same |
| Greek ano teleia and middle dot | different | same |

The application's own look-up before this work also called a dotless i and i the same; the fingerprint calls them different. Pairs the
fingerprint calls the same could collide in the backfill: they were left unconverted and reported by id (none were found on the
development database).

Not verified: Azure SQL Database itself, a live Key Vault, more than one instance, and durations at production size (the runbook,
section 10).
