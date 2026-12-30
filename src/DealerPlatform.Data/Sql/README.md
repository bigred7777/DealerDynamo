# Embedded SQL: the script rule

EF Core migrations are C# classes, but they apply hand-written SQL from the scripts in this folder via
`SqlScripts.Get` / `SqlScripts.GetBatches`. An applied migration never runs again, yet it reads its scripts at
whatever version is in the build — so a script edited after its migration shipped would make a fresh database
differ from an upgraded one. The rule below makes that impossible.

## Two kinds of script

| Kind | Where | Contains | Changes after merge? |
|---|---|---|---|
| **Frozen** | `Sql/*.sql` | tables, table types, CHECK constraints, manifest seed rows (`security.TableAccess` …), schema-bound predicate functions, roles and their static grants | **Never.** Ship a new migration instead. |
| **Repeatable** | `Sql/Repeatable/*.sql` | procedures and triggers, each `CREATE OR ALTER` (plus `GRANT`s to non-`dp_app` roles on them) | Freely — edit in place. |

* **Frozen scripts are hash-locked.** `Sql/frozen-hashes.json` holds the SHA-256 of each frozen script (BOM and
  carriage returns removed). `ScriptRuleTests.Frozen_scripts_match_checked_in_hashes` fails if a frozen script changes,
  disappears, or is added without an entry. If it fails because you edited one: revert, and put the change in a new
  migration (with a new frozen script if it needs SQL). Adding a brand-new frozen script: add its hash to the manifest.
* **Repeatables are re-applied on every deploy.** `DatabaseMigrator.MigrateAsync` applies the pending migrations (in the
  order and with the hold-back of people data encryption described below), then every repeatable batch in
  `SqlScripts.RepeatableNames` order (ordinal by file name, so keep the number prefixes), then
  `security.usp_RebuildTenantPolicies` and `security.usp_ApplyGrants`. The database
  therefore always runs the HEAD definition of every procedure and trigger, whichever migration first created it.
  `RepeatableApplyTests` proves re-applying is a no-op (routines, predicates and role permissions identical) and that
  every procedure and trigger in the database is defined by a repeatable.
* **The people backfill sits between the migrations (people data encryption Task 6).** `DatabaseMigrator.MigrateAsync`
  first applies the platform migrations up to `PeopleEncryptedColumns` (only when it is pending), then runs
  `PeopleBackfill` (every person of every dealership converted to the encrypted columns, in batches under the dealership's
  People lock, from C# with plain SQL: encryption needs the key-encryption key, which SQL cannot reach), then the rest of
  the platform migrations, the account migrations, the repeatables, policies and grants. It needs the key-encryption key
  only when someone is not converted yet; without it then, it refuses before changing anything (exit code 4). Like the
  numbered scripts, the backfill visits each dealership with its id in `SESSION_CONTEXT`, the tenant list read by a
  temporary dp_platform member (here inside a transaction that is rolled back).
* **Rollout step (c) is guarded (people data encryption Task 7).** Migration `PeopleEncryptedRequired` runs the frozen
  `011_people_conversion_guard.sql` first (THROW 50160, counts only, when any person of any dealership is not fully converted),
  and the migrator does not even reach it when the backfill was incomplete: it stops right after the backfill (exit code 5),
  so no account migration, repeatable, policy or grant of the new build is applied over a database the old build still runs
  on. `IdentityInviteFingerprintRequired` (Accounts) runs `012_invite_fingerprint_fill.sql` before the invitation's
  fingerprint becomes required. Once step (c) is applied the migrator does no people work. The superseded procedures
  `108`, `109` and `110` refuse every call (50162) but stay, because applied migrations create them mid-chain. Task 7 review: while
  `IdentityInviteFingerprintRequired` is pending, the migrator first counts (read only, per dealership) the invitations 012 could neither
  fill nor delete (of no existing dealership; orphans of a dealership with no people) and, if there are any, applies nothing (exit code 5,
  counts only), so the platform half of step (c) never commits without the account half. The migrator shows the counts our numbered scripts
  `PRINT` (only those messages, matched exactly; EF Core itself discards them). The API and the Workers refuse to start until the superseded
  `usp_CreateInvite` answers 50162 and a migrator run has completed (the completion marker below). `PeopleEncryptedRequired`'s Down refuses
  (50161, counts only) when people share a plain address (everyone created after the switch has N''): the unique plain index could not be
  rebuilt. Never migrate down past step (c) on a database a build from Task 7 on has written: the next migrator run would take the stale
  plain columns for the truth again.
* **Rollout step (d) removes the plain people columns (people data encryption Task 8).** The migrator takes both chains to step (c) first
  (platform to `PeopleEncryptedRequired`, then accounts to `IdentityInviteFingerprintRequired`, whose `012` still compares the plain
  addresses), then to their heads. `PeoplePlaintextRemoved` refuses (50163) unless that account migration has run, runs `011` again, then,
  outside its transaction, the frozen `013_people_audit_rewrite.sql` (old change-log rows of a person get markers; per dealership, batches
  of 1000, a re-run changes nothing), prints how many change-log rows belong to no dealership listed in `platform.Tenant` (row-level
  security hides them from the rewrite; a count only), drops the two defaults and columns (each only if still there; one transaction per
  attempt with a 3 s lock timeout, at most 5 attempts 5 s apart) and rebuilds `platform.User`, then `platform.AuditLog`, each by a command
  of its own (online on Azure SQL Database and on Enterprise/Developer, offline elsewhere); `IdentityInvitePlaintextRemoved` refuses
  (50164) while `platform.User` still has its plain `Email`, then does the same for `identity.Invite.Email`. The shared SQL is in
  `PeopleStepDSql.cs`. Every step can run again, so an interrupted run is finished by the next. The Downs restore empty columns only.
  The operator's runbook for all four steps is [docs/operations/people-data-encryption.md](../../../docs/operations/people-data-encryption.md).
* **Step (d) needs the operator's switch and a completed step (c) run (final review, 18 Dec 2026).** On a database with people the
  migrator applies step (d) only when, at the start of the run, all of these hold: the command line has `--remove-plain-people`; the
  completion marker is recorded (row `PeopleStepCRunCompleted` of `platform.MigratorMarker`, migration `MigratorRunMarker`, written as the
  very last action of a run that exits 0, after every migration, repeatable, the policy rebuild and the grants); step (c) is applied in full
  (the platform migration, the account migration, and the superseded `usp_CreateInvite` answering 50162); and the read-only verification of
  every person with the key is clean (exit 4 without a usable key, exit 5 when not clean, nothing changed either way). Otherwise the run
  applies everything up to step (c) and **holds step (d) and every later migration of both chains back**, prints one line naming the
  switch, and exits 0. A later migration's author must know this: on a database with people where the switch has not been used yet, a new
  migration (of either chain) whose id sorts after `PeoplePlaintextRemoved` or `IdentityInvitePlaintextRemoved` is not applied, and the
  API and the Workers of the build that needs it refuse to start, naming it. Without any person (a fresh database: no row at all in `platform.User`, people of a dealership
  missing from `platform.Tenant` included) everything is applied in one run, no switch needed. The
  run that applies step (c) must have run the drift pass, so with people and step (c) to come an unusable key refuses the run (exit 4).
  The migrator never migrates to a target below an applied migration (exit 6, nothing changed), so no `Down` ever runs from it. The API
  and the Workers start only with the marker recorded (dp_app reads `platform.MigratorMarker`, manifest `ReadOnly`; it writes nothing
  there).
* Repeatables may contain only `CREATE OR ALTER PROCEDURE|TRIGGER|FUNCTION|VIEW` batches, `GRANT` batches and
  `EXEC sys.sp_settriggerorder` batches (enforced by `ScriptRuleTests`). Grants to `dp_app` never go here — they come
  only from the `security.*` manifests via `usp_ApplyGrants`. A `GRANT EXECUTE … TO dp_platform` beside a privileged
  procedure is fine (`usp_ApplyGrants` touches only `dp_app`, and `CREATE OR ALTER` keeps existing permissions).
  `ALTER TRIGGER` drops a trigger's First/Last setting, so a trigger that must fire first re-sets its order in the same
  script, after its `CREATE OR ALTER`.
* Schema-bound functions used by security policies stay frozen: they cannot be altered while a policy binds them.
  Table types cannot be altered at all. Changing either means a migration that creates a new one.

### Grants outside the manifests (final fix wave T13)

The manifests and `usp_ApplyGrants` manage `dp_app` only: a manifest row can grant only to `dp_app`, and `usp_ApplyGrants`
revokes only `dp_app`'s permissions. Every grant to (or DENY for) any other role is therefore written inline, in one of three places:
the frozen script or migration that creates the role (its static grants), a repeatable (`GRANT EXECUTE … TO <role>` beside the
procedure), or a migration (any later table, column, schema or DENY grant), whose `Down` revokes it (or drops the object or role).
Every such grant today (checked against its source):

* `dp_platform` (the ops endpoints' login): a member of `dp_app`, plus `SELECT ON platform.Tenant` (frozen `004_db_roles.sql`),
  plus:
  * `GRANT EXECUTE` beside its procedure (repeatables): `platform.usp_CreateTenant`, `platform.usp_CreateTenantV2` (people data
    encryption Task 1, `Repeatable/119`; never in `security.ProcAccess`), `usp_SetTenantStatus`, `usp_SetFeatureFlag`,
    `usp_LinkIdentity`, `identity.usp_CreateInvite`, `identity.usp_CreateInviteV2` (`Repeatable/117`; also in `security.ProcAccess`, like
    `usp_CreateInvite`), `integration.usp_AssignInboundAddress`, `usp_RetireInboundAddress`,
    `usp_PutProviderConnectionSecret`, `web.usp_VerifySiteDomain`, `chat.usp_ListSupportInbox` (chat plan Task 1, `Repeatable/830`:
    every dealership's row of the RLS-excluded, ProcOnly `chat.SupportInbox`, for the staff inbox; never in `security.ProcAccess`, so
    `dp_app` cannot run it). `chat.usp_TouchSupportInbox` is not an inline grant: it is in `security.ProcAccess`, so `dp_app` holds
    EXECUTE and `dp_platform` reaches it through its `dp_app` membership (a staff reply touches the inbox on an operator connection
    with the tenant pinned).
  * Migration `PlatformEntitlements`: `INSERT ON platform.TenantEntitlement` and `UPDATE ON platform.TenantEntitlement (EffectiveTo,
    UpdatedAt, UpdatedBy)`; no DELETE.
  * Migration `IntegrationProviderConnections`: `DENY EXECUTE ON integration.usp_GetProviderConnectionSecret` (it inherits the
    EXECUTE `dp_app` holds; operators never read a secret back).
  * Migration `CrmConsentCapturedBy`: `INSERT, DELETE ON crm.ThirdPartyConsentSource` (manifest `ReadOnly` for `dp_app`).
  * Migration `PlatformImpersonationSession` (Plan 5 Task 6): `SELECT, INSERT ON platform.ImpersonationSession` and
    `UPDATE ON platform.ImpersonationSession (ExpiresAt, EndedAt, UpdatedAt, UpdatedBy)`; that table's manifest row is `None`, so
    `dp_app` (tenant users) can neither read nor write a session, and `dp_platform` holds only these grants on it.
  * Migration `PlatformTenantSettingClear` (staff console Task 12): `DELETE ON platform.TenantSetting`, for clearing a store's own
    setting value. Since migration `PlatformTenantSettingDealerClear` (Plan 7 Task 1) the manifest row is `ReadWriteDelete`, so
    `dp_app` (a dealer clearing a store's own value) holds DELETE through the manifest too, bound to its tenant by RLS; this inline
    grant is then redundant (dp_platform is a member of dp_app) but stays, because an applied migration is never edited.
* `dp_relay` (the outbox/inbox relay): frozen `004_db_roles.sql` grants `SELECT, UPDATE` on `platform.OutboxMessage` and
  `platform.InboxMessage` and denies `UPDATE (TenantId)` on both; migration `RelayColumnGrants` narrows the outbox update to
  `UPDATE (DispatchedAt, Attempts)` and revokes its inbox permissions, the inbox's `TenantId` DENY included; migration
  `OutboxPoison` adds `UPDATE (PoisonedAt)` on `platform.OutboxMessage`. `RelayColumnGrants` does not name the outbox's
  `DENY UPDATE (TenantId)`; whether its table-level `REVOKE UPDATE` clears that column entry or not, the relay cannot change an
  outbox message's `TenantId`, because its only `UPDATE` grants on the table are the three columns above.
* `dp_identity` (the account store, frozen `006_identity_role.sql`; not a member of `dp_app`): `SELECT, INSERT, UPDATE, DELETE ON
  SCHEMA::identity` with `DENY INSERT, UPDATE, DELETE` on `identity.__AccountsMigrationsHistory` and `identity.Invite` (the
  `AccountStore` migration of `DealerPlatform.Identity`), `EXECUTE ON platform.usp_AcceptInviteLink` (`Repeatable/109`) and
  `EXECUTE ON platform.usp_AcceptInviteLinkV2` (`Repeatable/118`, people data encryption Task 1).
* `dp_scheduler` (the Workers' scheduler, frozen `007_scheduled_jobs.sql`): `EXECUTE` on `platform.usp_ClaimDueJobs`,
  `usp_CompleteJob`, `usp_FailJob` and `usp_ReleaseJob` (`Repeatable/121`).
* `dp_killswitch` (migration `CrmConsentCapturedBy`, the Workers' third-party consent kill switch login,
  `ConnectionStrings:KillSwitch`): a member of `dp_app`, plus one inline column grant,
  `UPDATE ON platform.TenantEntitlement (EffectiveTo, UpdatedAt, UpdatedBy)`. Nothing else may be granted to it. The
  Workers check that grant (`HAS_PERMS_BY_NAME`) at startup outside Development/Test and on every kill-switch run.
  As a member of `dp_app` it also inherits what the manifests grant `dp_app`, including `DELETE ON platform.TenantSetting`
  (manifest `ReadWriteDelete` since `PlatformTenantSettingDealerClear`), bound to the session's tenant by RLS.

`usp_ApplyGrants` never touches these, so a manifest change cannot widen or remove them; review any new inline grant as a
security change.

## Migrations and repeatables

A migration may EXEC a repeatable mid-chain when something later in the chain needs the routine to exist — the
security procedures (every migration ends with `usp_RebuildTenantPolicies` / `usp_ApplyGrants`), a procedure named in
`security.ProcAccess` (`usp_ApplyGrants` rejects rows for missing procedures), or a trigger declared with `HasTrigger`.
It does so by name (`SqlScripts.GetBatches("701_usp_post_journal_entry")`), never by copying the routine's body.
Its `Down` drops what it created.

**Repeatables must tolerate older schemas.** A repeatable EXEC'd mid-chain runs at its HEAD text against the schema as
it is at that point of the chain. So when you change a repeatable:

* it may reference only objects and columns that exist at **every** point where a migration EXECs it, or
* the new dependency must be created by the same migration that first EXECs the repeatable (only possible before that
  migration is merged), or
* split the new behaviour into a new repeatable that only the new migration EXECs (the migrator applies it everywhere
  afterwards).

Building a fresh database (the test fixture does on every run) catches a violation: the old migration fails to compile
the routine.

## Deploys are roll-forward only

Production is never migrated down. A bad change is fixed by a new migration (and/or a corrected repeatable) shipped
forward; `Down` methods exist for local development and must keep working, which
`MigrationRoundTripTests` checks on every run: a fresh, unseeded database (separate from the shared test database) is
migrated to head, down to 0 (nothing may be left but the history table and EF's empty schemas), and back to head, and
must then equal the fixture's fresh build. A migration's `Down` drops the routines its `Up` created, removes its manifest
rows and policies before its tables, and re-runs `usp_ApplyGrants`.

## Future gate (not yet in CI)

Once there is a release tag: a CI test that builds one database fresh at HEAD and another by upgrading from the last
release tag's schema, and compares routines, predicates, permissions and table definitions. Out of scope until the first
release exists.
