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
