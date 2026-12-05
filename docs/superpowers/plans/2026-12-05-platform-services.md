# Platform Services Implementation Plan (Plan 2 of 5)

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build the shared runtime every product sits on: an ASP.NET Core API host with ASP.NET Core Identity sign-in (mandatory MFA) and tenant resolution, permission and rooftop authorization, field encryption, an audit trail, the transactional outbox with a RabbitMQ relay and consumer framework, Redis caching, locks and rate limits, real-time notifications, and the operator console for onboarding and support.

**Architecture:** Plan 1's `DealerPlatform.Data` stays the single data layer and gains EF interceptors (soft delete, audit, outbox capture, denied-column protection). New libraries hold one concern each: `DealerPlatform.Identity` (ASP.NET Core Identity account store in its own `identity` schema and login), `DealerPlatform.Security` (encryption), `DealerPlatform.Messaging` (RabbitMQ topology, publisher, outbox relay, consumer host), `DealerPlatform.Caching` (Redis). Two hosts compose them: `DealerPlatform.Api` (HTTP + SignalR) and `DealerPlatform.Workers` (relay + consumers). Integration tests run against real SQL Server, RabbitMQ and Redis containers.

**Tech Stack:** .NET 10, ASP.NET Core 10 (minimal APIs, `Microsoft.AspNetCore.Identity.EntityFrameworkCore`, cookie authentication, SignalR with `Microsoft.AspNetCore.SignalR.StackExchangeRedis`), EF Core 10, `RabbitMQ.Client` 7.x, `StackExchange.Redis` 2.x, xUnit, `Testcontainers.MsSql` / `.RabbitMq` / `.Redis`, `Microsoft.AspNetCore.Mvc.Testing`.

**Spec:** `docs/superpowers/specs/2026-12-05-dealer-platform-design.md` — sections 5.2 (shape), 5.4 (isolation and security), 5.5 (messaging), 5.6 (caching), 6.1 (platform tables), 12 (revisions). Plan 1 (`docs/superpowers/plans/2026-12-05-database-foundation.md`) and `src/DealerPlatform.Data/Sql/README.md` describe what exists.

**Branch:** `feat/platform-services`, created from `feat/database-foundation` (PR #1, unmerged). Rebase onto `main` once PR #1 merges.

## Global Constraints

- Everything from Plan 1's Global Constraints still binds (net10.0, nullable + warnings-as-errors, composite tenant FKs, manifest grants, `HasTrigger`, frozen vs repeatable SQL scripts per `Sql/README.md`, no commercially licensed libraries).
- New tables or grants ship as new EF migrations; frozen scripts never change (`ScriptRuleTests` hash lock). New procedures and triggers are repeatables (`Sql/Repeatable/`, `CREATE OR ALTER`).
- The app connects as `dp_app`, the relay as `dp_relay`, the operator console as `dp_platform`, the account store as `dp_identity` (schema `identity` only). No runtime component connects as `db_owner`.
- Sign-in is ASP.NET Core Identity with cookies (user decision); every staff and operator account must use an authenticator app (TOTP). Passwords and authenticator keys never leave the `identity` schema; tenant data never enters it.
- `PlatformDbContext` must never be pooled (`AddDbContextPool`); its tenant interceptor is per instance.
- Secrets never live in committed config: connection strings, the key-encryption key and RabbitMQ/Redis credentials come from environment variables or user secrets. `appsettings.json` holds only non-secret defaults.
- Logs carry `TenantId`, `UserId` and `CorrelationId`, never PII, decrypted values, ciphertext, tokens or message payloads.
- HTTP correlation header: `X-Correlation-Id` (generated when absent, echoed on the response, copied into every outbox message and log scope).
- Message envelope fields exactly: `MessageId`, `Type`, `RoutingKey`, `TenantId`, `RooftopId`, `CorrelationId`, `OccurredAt`, `Payload` (spec 5.5).
- Exchanges exactly: one durable topic exchange per domain — `crm`, `inventory`, `sales`, `service`, `parts`, `accounting`, `web`, `integration`, `platform` — routing key `{domain}.{entity}.{event}` (spec 5.5).
- Redis key prefix: `dp:{environment}:` then `t:{tenantId}:` for tenant data (spec 5.6). Every key has a TTL.
- Errors from the API use RFC 9457 problem details (`application/problem+json`).

## Review Focus

1. **A worker thread handles tenant A's message, then tenant B's.** Expect B's handler to see only B's rows; tenant context must be per message scope, never ambient or static. Test in Task 9.
2. **The relay crashes between publishing and marking a message dispatched.** Expect a duplicate delivery that consumers absorb (inbox idempotency), never a lost message. Test in Tasks 8 and 9.
3. **A user is disabled, a tenant suspended, or a password reset, while a sign-in cookie is still valid.** Expect requests to be refused within 60 seconds, not at cookie expiry. Test in Task 12.
4. **Redis is unavailable.** Expect reads to fall back to SQL, rate limits on public forms to fail open with a warning, and distributed locks to fail closed (the operation refuses rather than runs unguarded). Test in Task 10.
5. **Ciphertext copied from one tenant's row to another's, or between columns.** Expect decryption to fail rather than return the other value. Test in Task 5.

---

## File Structure

```
src/DealerPlatform.Data/                      (existing; additions)
  Interceptors/SoftDeleteInterceptor.cs
  Interceptors/DeniedColumnInterceptor.cs
  Interceptors/AuditInterceptor.cs
  Interceptors/OutboxCapture.cs               # IOutbox implementation used by PlatformDbContext
  Common/UtcDateTimeConverter.cs
  Auditing/IAudited.cs, AuditSettings.cs
  Platform/TenantDataKey.cs                   # new table (Task 5)
  Migrations/...                              # one per task that changes schema or grants
  Sql/Repeatable/1xx_*.sql                    # new platform procs (Tasks 3, 13)
src/DealerPlatform.Identity/
  IdentityAccount.cs, IdentityInvite.cs, AccountsDbContext.cs, IdentitySetup.cs, InviteService.cs, Migrations/
src/DealerPlatform.Security/
  Encryption/IFieldEncryptor.cs, AesGcmFieldEncryptor.cs, DataKeyStore.cs
  Encryption/IKeyEncryptionKeyProvider.cs, LocalKeyEncryptionKeyProvider.cs
  Encryption/SensitiveFieldReader.cs
src/DealerPlatform.Messaging/
  IntegrationEvent.cs, Topology.cs, RabbitMqConnection.cs, EventPublisher.cs
  Outbox/OutboxRelay.cs, OutboxRelayOptions.cs
  Consumers/IIntegrationEventHandler.cs, ConsumerHost.cs, ConsumerOptions.cs, MessageTenantContext.cs
src/DealerPlatform.Caching/
  RedisKeys.cs, TenantSettingsCache.cs, DistributedLock.cs, RateLimiter.cs, CacheInvalidation.cs
src/DealerPlatform.Api/
  Program.cs
  Hosting/CorrelationMiddleware.cs, ProblemDetailsSetup.cs, HealthChecks.cs
  Auth/AuthSetup.cs, AccountEndpoints.cs, TenantResolutionMiddleware.cs, RequestTenantContext.cs, IdentityResolver.cs
  Authorization/PermissionService.cs, PermissionRequirement.cs, RooftopScope.cs
  Endpoints/MeEndpoints.cs, OpsEndpoints.cs
  Realtime/NotificationsHub.cs
src/DealerPlatform.Workers/
  Program.cs, Handlers/RealtimeNotificationHandler.cs
tests/DealerPlatform.Testing/                 # shared fixtures (moved from Data.Tests)
  SqlServerFixture.cs, RabbitMqFixture.cs, RedisFixture.cs, PlatformFixture.cs
  TenantScope.cs, TestData.cs, TestSignIn.cs
tests/DealerPlatform.Data.Tests/              (existing; uses DealerPlatform.Testing)
tests/DealerPlatform.Platform.Tests/          # all Plan 2 tests
  <Area>/<Area>Tests.cs
```

Convention (Plan 1 ruling R6) still applies: entity + configuration in one file per table.

---

### Task 1: Shared test infrastructure with SQL Server, RabbitMQ and Redis

**Files:**
- Create: `tests/DealerPlatform.Testing/DealerPlatform.Testing.csproj` (class library referencing xUnit and Testcontainers)
- Move: `SqlServerFixture.cs`, `TenantScope.cs`, `TestData.cs`, `Db.cs` and routing helpers from `tests/DealerPlatform.Data.Tests/Infrastructure/` into it (namespace `DealerPlatform.Testing`)
- Create: `tests/DealerPlatform.Testing/RabbitMqFixture.cs`, `RedisFixture.cs`, `PlatformFixture.cs`
- Create: `tests/DealerPlatform.Platform.Tests/DealerPlatform.Platform.Tests.csproj`, `Infrastructure/HarnessTests.cs`
- Modify: `DealerPlatform.sln`, `tests/DealerPlatform.Data.Tests/*` (usings only)

**Interfaces:**
- Produces: `RabbitMqFixture : IAsyncLifetime` with `string AmqpUri` (image `rabbitmq:4-management-alpine`); `RedisFixture : IAsyncLifetime` with `string ConnectionString` (image `redis:7-alpine`); `PlatformFixture : IAsyncLifetime` composing all three (`Sql`, `Rabbit`, `Redis` properties) with xUnit collection `"platform"`. `SqlServerFixture` keeps every existing member.

- [ ] **Step 1:** Write `HarnessTests.All_three_containers_are_reachable`: `SELECT 1` on `Sql.AppConnectionString`; open an AMQP connection and declare/delete a temporary queue; Redis `PING` returns `PONG`.
- [ ] **Step 2:** Run `dotnet test tests/DealerPlatform.Platform.Tests --filter HarnessTests` → FAIL (project missing).
- [ ] **Step 3:** Create the library and fixtures; move the shared files; update Data.Tests usings. Ryuk stays controllable by `TESTCONTAINERS_RYUK_DISABLED`.
- [ ] **Step 4:** Run `dotnet test` (whole solution) → all Plan 1 tests still pass, harness test passes.
- [ ] **Step 5:** Commit `test: shared fixtures with SQL Server, RabbitMQ and Redis`.

---

### Task 2: EF hardening — soft delete, denied columns, UTC, pooling guard

**Files:**
- Create: `src/DealerPlatform.Data/Interceptors/SoftDeleteInterceptor.cs`, `DeniedColumnInterceptor.cs`, `Common/UtcDateTimeConverter.cs`
- Modify: `PlatformDbContext.cs`, `Common/ModelConventions.cs`
- Create migration: `NarrowCrmDeletes`
- Test: `tests/DealerPlatform.Platform.Tests/Data/EfHardeningTests.cs`

**Interfaces:**
- Produces: `SoftDeleteInterceptor : SaveChangesInterceptor` — every `Deleted` entry of an `ISoftDeletable` entity becomes `Modified` with `IsDeleted = true`; non-soft-deletable deletes pass through. `context.HardDelete(entity)` (extension in the same file) bypasses it for the rare legitimate purge.
- Produces: `DeniedColumnInterceptor : SaveChangesInterceptor` reading a static map built from `security.ColumnDeny` names: (`web.SiteDomain`: `VerifiedAt`, `Hostname`), (`platform.User`: `IdentityProviderSubject`), (`parts.PartStock`: `OnHand`, `PartId`, `LastSaleAt`). For `Modified` entries it sets `IsModified = false` on those properties when the current value equals the original value, and throws `DeniedColumnWriteException(table, column)` when the value actually changed. (`db.Update(detached)` then works instead of failing with SQL error 230.)
- Produces: all `DateTime`/`DateTime?` properties read back with `DateTimeKind.Utc` (`UtcDateTimeConverter`, applied by `ModelConventions`); writes of non-UTC kinds throw.
- Produces: `PlatformDbContext` throws `InvalidOperationException("PlatformDbContext must not be pooled")` in `OnConfiguring` when the options carry a pool size (`CoreOptionsExtension.MaxPoolSize` set).
- Convention guards (Plan 1 deferred minors): the composite-FK rewrite leaves an explicitly configured FK index alone and skips FKs whose principal key is not `Id`.
- Migration `NarrowCrmDeletes`: `TableAccess` for `crm.Message`, `crm.Activity`, `crm.LeadRawPayload` changes from `ReadWriteDelete` to `ReadWrite` (history the app must not erase), then `EXEC security.usp_ApplyGrants`.

- [ ] **Step 1:** Write `EfHardeningTests`: `Remove_on_soft_deletable_sets_IsDeleted` (customer row still exists, `IsDeleted = 1`, hidden from queries); `Remove_on_non_soft_deletable_deletes`; `HardDelete_purges_soft_deletable`; `Detached_update_of_site_domain_succeeds_when_denied_columns_unchanged`; `Changing_VerifiedAt_through_ef_throws_DeniedColumnWriteException`; `DateTimes_read_back_as_utc`; `Local_kind_datetime_write_throws`; `Pooled_context_registration_throws`; `App_cannot_delete_message_activity_or_raw_payload` (229).
- [ ] **Step 2:** Run `--filter EfHardeningTests` → FAIL.
- [ ] **Step 3:** Implement; register interceptors in `PlatformDbContext.OnConfiguring` alongside `TenantSessionInterceptor`; add the migration.
- [ ] **Step 4:** Run `dotnet test` (whole solution) → PASS; `dotnet ef migrations has-pending-model-changes` clean.
- [ ] **Step 5:** Commit `feat(data): soft delete, denied-column protection, UTC dates, pooling guard`.

---

### Task 3: Database grant hardening

**Files:**
- Modify: `src/DealerPlatform.Data/Sql/Repeatable/005_usp_apply_grants.sql`, `102_usp_provision_tenant_roles.sql`, `100_platform_identity_route.sql`
- Create migration: `RelayColumnGrants`
- Test: `tests/DealerPlatform.Platform.Tests/Data/GrantHardeningTests.cs`

**Interfaces:**
- `usp_ApplyGrants` additionally throws when `dp_app`, `dp_relay` or `dp_platform` is a member of any role other than the intended (`dp_platform` ∈ `dp_app` only), owns any schema, or when `public` holds any permission on a user object or schema outside `sys`/`INFORMATION_SCHEMA`.
- Migration `RelayColumnGrants`: replaces `dp_relay`'s table-wide UPDATE on `platform.OutboxMessage` with column UPDATE on (`DispatchedAt`, `Attempts`); revokes `dp_relay`'s grants on `platform.InboxMessage` (consumers write the inbox as `dp_app`).
- `usp_ProvisionTenantRoles` throws `50044` "role name already used by a custom role: {name}" instead of a raw unique violation.
- `trg_User_IdentityRoute` returns early when `UPDATE(IdentityProviderSubject)` is false on UPDATE.

- [ ] **Step 1:** Write `GrantHardeningTests`: `ApplyGrants_throws_if_dp_app_added_to_db_datareader` (add membership as admin, expect throw, remove in `finally`); `ApplyGrants_throws_on_public_grant`; `Relay_can_update_only_dispatch_columns` (UPDATE `PayloadJson` as `dp_relay` → 230; `DispatchedAt` succeeds); `Relay_cannot_read_inbox` (229); `Provisioning_clash_raises_50044`; `Non_subject_user_update_leaves_route_untouched` (route row's `rowversion` or a probe column unchanged).
- [ ] **Step 2:** Run `--filter GrantHardeningTests` → FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `dotnet test` → PASS.
- [ ] **Step 5:** Commit `feat(data): stricter grant convergence and relay column scope`.

---

### Task 4: Audit trail

**Files:**
- Create: `src/DealerPlatform.Data/Auditing/IAudited.cs`, `AuditSettings.cs`, `Interceptors/AuditInterceptor.cs`
- Modify: entity classes listed below (add `IAudited`), `PlatformDbContext.cs`
- Test: `tests/DealerPlatform.Platform.Tests/Data/AuditTests.cs`

**Interfaces:**
- Produces: marker `IAudited`. Applied to: every `sales.*` and `fi.*` entity, `platform.User`, `Role`, `RolePermission`, `UserRooftopRole`, `FeatureFlag`, `Subscription`, `TenantSetting`, `accounting.Account`, `FiscalPeriod`, `AccountingCompany`, `crm.ContactConsent`.
- Produces: `AuditInterceptor : SaveChangesInterceptor` writing one `platform.AuditLog` row per added/modified/deleted `IAudited` entry in the same SaveChanges: `EntityType` = CLR type name, `Action` ∈ `Insert|Update|Delete|SoftDelete`, `BeforeJson`/`AfterJson` holding only scalar properties that changed (all scalars on insert), **excluding** properties of type `byte[]` and any property whose name ends in `Encrypted` or equals `EncryptionKeyId`, `RowVersion`, `UpdatedAt`, `UpdatedBy`; `UserId` from `ITenantContext`; `IpAddress` from `IRequestInfo` (interface in `Auditing/`, `string? IpAddress { get; }`, null outside HTTP). `PlatformDbContext` gains optional constructor parameters `IRequestInfo? requestInfo = null, ICorrelationContext? correlation = null` (create `Tenancy/ICorrelationContext.cs` — `Guid CorrelationId { get; }` — in this task so the constructor changes once), exposed to interceptors through the context instance.
- Produces: `public static Task AuditReadAsync(this PlatformDbContext db, string entityType, Guid entityId, string field, CancellationToken ct)` writing `Action = "Read:{field}"` (used by Task 5's sensitive reads).

- [ ] **Step 1:** Write `AuditTests`: `Insert_of_deal_writes_audit_row_with_after_json`; `Update_records_only_changed_fields`; `Soft_delete_recorded_as_SoftDelete`; `Encrypted_columns_never_appear_in_audit_json` (update a `CreditApplication` encrypted field + a plain field; JSON contains only the plain field); `Non_audited_entity_writes_nothing`; `Audit_row_rolls_back_with_failed_save`; `Audit_rows_are_tenant_scoped` (tenant B can't read A's audit rows).
- [ ] **Step 2:** Run `--filter AuditTests` → FAIL.
- [ ] **Step 3:** Implement. The interceptor must run after `SoftDeleteInterceptor` so soft deletes are classified correctly.
- [ ] **Step 4:** Run `dotnet test` → PASS.
- [ ] **Step 5:** Commit `feat(data): audit trail for deals, F&I, permissions and accounting setup`.

---

### Task 5: Envelope encryption for sensitive fields

**Files:**
- Create: `src/DealerPlatform.Security/DealerPlatform.Security.csproj`, `Encryption/*` (see File Structure)
- Create: `src/DealerPlatform.Data/Platform/TenantDataKey.cs`; migration `TenantDataKeys`
- Test: `tests/DealerPlatform.Platform.Tests/Security/EncryptionTests.cs`

**Interfaces:**
- Produces table `platform.TenantDataKey : TenantEntity` — `KeyId NVARCHAR(100)` (unique per tenant, format `dek-{yyyyMMddHHmmss}-{8 hex}`), `WrappedKey VARBINARY(512)`, `KekId NVARCHAR(200)`, `ActivatedAt DATETIME2(3)`, `RetiredAt DATETIME2(3) NULL`; at most one active (`RetiredAt IS NULL`) per tenant (filtered unique index). TableAccess `ReadInsert`, plus ColumnDeny none (retire happens via repeatable proc `platform.usp_RetireDataKey @KeyId`, in `ProcAccess`).
- Produces: `IKeyEncryptionKeyProvider { string KekId { get; } byte[] Wrap(byte[] dek); byte[] Unwrap(string kekId, byte[] wrapped); }`; `LocalKeyEncryptionKeyProvider` reads a base64 32-byte key from configuration `Encryption:LocalKek` (environment variable `Encryption__LocalKek`) and wraps with AES-256-GCM; refuses to start when the key is missing or the host environment is `Production` (cloud KMS providers come later behind the same interface).
- Produces: `IFieldEncryptor { Task<EncryptedValue> EncryptAsync(Guid tenantId, string purpose, string plaintext, CancellationToken ct); Task<string> DecryptAsync(Guid tenantId, string purpose, EncryptedValue value, CancellationToken ct); }` with `record EncryptedValue(byte[] Ciphertext, string KeyId)`. `AesGcmFieldEncryptor`: AES-256-GCM with the tenant's active DEK (created on first use via `DataKeyStore`, cached unwrapped in memory for 10 minutes); blob layout `0x01 | nonce(12) | ciphertext | tag(16)`; associated data = UTF-8 of `"{tenantId:N}|{purpose}"`. `purpose` strings are fixed constants in `Encryption/Purposes.cs`, e.g. `crm.CustomerSensitive.Ssn`, `crm.CustomerSensitive.DateOfBirth`, `crm.CustomerSensitive.DriverLicenseNumber`, `fi.CreditApplication.Income`, `fi.CreditApplication.Employer`, `fi.CreditApplication.Residence`, `fi.CreditReport.Report`.
- Produces: `SensitiveFieldReader.ReadAsync(PlatformDbContext db, string entityType, Guid entityId, string purpose, EncryptedValue value, CancellationToken ct)` → decrypts and calls `db.AuditReadAsync` (Task 4) in the same unit of work. All application decrypts go through it.
- Rotation: `DataKeyStore.RotateAsync(tenantId)` retires the active key and activates a new one; old ciphertext still decrypts by `KeyId`.

- [ ] **Step 1:** Write `EncryptionTests`: `Round_trip_returns_plaintext`; `Ciphertext_is_nondeterministic` (two encryptions differ); `Decrypt_with_other_tenant_fails` (Review Focus 5: throws `CryptographicException`); `Decrypt_with_other_purpose_fails`; `Tampered_ciphertext_fails`; `Old_ciphertext_decrypts_after_rotation`; `Data_key_is_stored_wrapped_never_plain` (stored bytes ≠ unwrapped key, length > 32); `Sensitive_read_writes_audit_row`; `Missing_local_kek_refuses_to_start`; `Customer_ssn_end_to_end` (encrypt into `CustomerSensitive`, save as app login, read back via `SensitiveFieldReader`).
- [ ] **Step 2:** Run `--filter EncryptionTests` → FAIL.
- [ ] **Step 3:** Implement; add the migration with TableAccess/ProcAccess rows, rebuild + grants.
- [ ] **Step 4:** Run `dotnet test` → PASS.
- [ ] **Step 5:** Commit `feat(security): envelope encryption with per-tenant data keys`.

---

### Task 6: RabbitMQ topology and publisher

**Files:**
- Create: `src/DealerPlatform.Messaging/DealerPlatform.Messaging.csproj`, `IntegrationEvent.cs`, `Topology.cs`, `RabbitMqConnection.cs`, `EventPublisher.cs`
- Test: `tests/DealerPlatform.Platform.Tests/Messaging/TopologyAndPublisherTests.cs`

**Interfaces:**
- Produces: `public sealed record IntegrationEvent(Guid MessageId, string Type, string RoutingKey, Guid TenantId, Guid? RooftopId, Guid CorrelationId, DateTime OccurredAt, JsonElement Payload)`, serialized as JSON (camelCase) in the message body; AMQP properties: `MessageId`, `CorrelationId`, `Type`, `ContentType = application/json`, `DeliveryMode = Persistent`, header `x-tenant-id`.
- Produces: `Topology.DeclareAsync(IChannel ch, CancellationToken ct)` (idempotent): the nine domain exchanges (topic, durable); exchange `dp.retry` (direct) and `dp.parking` (direct). `Topology.DeclareConsumerQueueAsync(IChannel ch, string queue, IEnumerable<string> bindings, IReadOnlyList<TimeSpan> retryDelays, CancellationToken ct)` declares the quorum queue `queue` bound to each `{exchange}:{routingKeyPattern}` binding; retry queues `{queue}.retry.{n}` (classic, `x-message-ttl` = delay n, dead-lettering back to the main queue via the default exchange); parking queue `{queue}.parking`.
- Produces: `RabbitMqConnection` (singleton; `IConnection` with automatic recovery; options `RabbitMq:Uri`, `RabbitMq:ClientName`). `IEventPublisher.PublishAsync(IntegrationEvent e, CancellationToken ct)` — channel with publisher confirms (`CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true)`), `mandatory: true`; throws `UnroutableMessageException` on basic.return and `PublishNotConfirmedException` on nack/timeout (5 s default).

- [ ] **Step 1:** Write tests: `Topology_declare_is_idempotent` (twice, no error; all nine exchanges exist via management API or passive declare); `Published_event_arrives_with_envelope_and_properties` (bind a temp queue to `crm` `crm.lead.*`, publish `crm.lead.received`, assert body round-trips and properties set); `Unroutable_routing_key_throws_UnroutableMessageException`; `Publish_survives_broker_connection_recovery` (close the connection server-side via management API, publish again after recovery succeeds).
- [ ] **Step 2:** Run `--filter TopologyAndPublisherTests` → FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run → PASS.
- [ ] **Step 5:** Commit `feat(messaging): RabbitMQ topology and confirmed publisher`.

---

### Task 7: Outbox capture in the unit of work

**Files:**
- Create: `src/DealerPlatform.Data/Interceptors/OutboxCapture.cs`
- Modify: `PlatformDbContext.cs`
- Test: `tests/DealerPlatform.Platform.Tests/Messaging/OutboxCaptureTests.cs`

**Interfaces:**
- Consumes: `ICorrelationContext` and the optional constructor parameter, both created in Task 4.
- Produces: `PlatformDbContext.Outbox` of type `IOutbox { void Enqueue<T>(string routingKey, T payload, Guid? rooftopId = null); }`. `Enqueue` adds an `OutboxMessage` to the context (TenantId from `ITenantContext`, throws if null; `Type` = routing key; `CorrelationId` from `ICorrelationContext` when supplied, otherwise one new Guid per context instance; `OccurredAt` = UTC now; `PayloadJson` = `System.Text.Json` camelCase). It is written by the same `SaveChanges`, so it commits or rolls back with the business change (spec 5.5 transactional outbox).
- Routing keys are validated against `^(crm|inventory|sales|service|parts|accounting|web|integration|platform)\.[a-z_]+\.[a-z_]+$`.

- [ ] **Step 1:** Write tests: `Enqueued_message_commits_with_business_change`; `Rolled_back_transaction_leaves_no_outbox_row`; `Enqueue_without_tenant_throws`; `Invalid_routing_key_throws`; `Correlation_id_flows_from_context`.
- [ ] **Step 2:** Run → FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run → PASS.
- [ ] **Step 5:** Commit `feat(data): transactional outbox capture`.

---

### Task 8: Outbox relay

**Files:**
- Create: `src/DealerPlatform.Messaging/Outbox/OutboxRelay.cs`, `OutboxRelayOptions.cs`
- Test: `tests/DealerPlatform.Platform.Tests/Messaging/OutboxRelayTests.cs`

**Interfaces:**
- Consumes: `IEventPublisher` (Task 6); `dp_relay` connection string (`ConnectionStrings:Relay`).
- Produces: `OutboxRelay : BackgroundService` with `Task<int> RelayOnceAsync(CancellationToken ct)` (public for tests; returns messages dispatched). Options: `BatchSize = 100`, `PollInterval = 1 s`, `MaxAttempts = 10`.
- Algorithm per batch (ADO.NET on the relay login, no tenant context — the relay predicate grants cross-tenant access):
  1. `BEGIN TRAN; SELECT TOP (@batch) ... FROM platform.OutboxMessage WITH (UPDLOCK, READPAST, ROWLOCK) WHERE DispatchedAt IS NULL AND Attempts < @max ORDER BY OccurredAt;`
  2. Publish each (envelope `MessageId` = outbox row `Id`); on success `UPDATE ... SET DispatchedAt = SYSUTCDATETIME()`; on failure `SET Attempts = Attempts + 1` and stop the batch.
  3. `COMMIT`. A crash after publish and before commit re-publishes those rows later (at-least-once; consumers dedupe on `MessageId`).
- Rows reaching `MaxAttempts` are logged at error level once (`OutboxMessagePoisoned`, with `Id`, `TenantId`, `RoutingKey`).

- [ ] **Step 1:** Write tests: `Relay_publishes_all_tenants_messages_and_marks_them` (rows for tenants A and B arrive on a bound queue; `DispatchedAt` set); `Broker_down_increments_attempts_and_leaves_undispatched` (point the publisher at a closed port); `Two_relays_in_parallel_publish_each_message_once` (200 rows, two `RelayOnceAsync` loops concurrently; consumer queue receives 200 distinct `MessageId`s); `Crash_after_publish_redelivers_same_message_id` (Review Focus 2: publish succeeds, transaction rolled back by test hook, next run publishes the same `MessageId` again); `Poisoned_message_stops_being_selected`.
- [ ] **Step 2:** Run → FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run → PASS.
- [ ] **Step 5:** Commit `feat(messaging): outbox relay`.

---

### Task 9: Consumer framework with tenant scope, idempotency and retries

**Files:**
- Create: `src/DealerPlatform.Messaging/Consumers/IIntegrationEventHandler.cs`, `ConsumerHost.cs`, `ConsumerOptions.cs`, `MessageTenantContext.cs`
- Test: `tests/DealerPlatform.Platform.Tests/Messaging/ConsumerTests.cs`

**Interfaces:**
- Produces: `public interface IIntegrationEventHandler { string Name { get; } IReadOnlyList<string> Bindings { get; } Task HandleAsync(IntegrationEvent e, PlatformDbContext db, CancellationToken ct); }` — `Name` becomes the queue (`dp.{Name}`) and the inbox `Consumer` value; `Bindings` are `"{exchange}:{pattern}"`.
- Produces: `MessageTenantContext : ITenantContext, ICorrelationContext` (scoped, set once per message from the envelope; `UserId` null). Registered so that a `PlatformDbContext` resolved inside the message scope carries that tenant.
- Produces: `ConsumerHost : BackgroundService` — per handler: declare queue via `Topology.DeclareConsumerQueueAsync`, prefetch 16, manual ack. Per message: new DI scope → set `MessageTenantContext` → open transaction → `INSERT platform.InboxMessage (TenantId, MessageId, Consumer)`; unique violation (2601/2627) → rollback, ack, skip (duplicate) → else call handler → `SaveChanges` → commit → ack. On handler exception: rollback; if the `x-retry-count` header < `RetryDelays.Count`, publish a copy to `{queue}.retry.{n}` with the header incremented and ack the original; otherwise publish to `{queue}.parking` and ack, logging `MessageParked`. Default `RetryDelays = [5 s, 30 s, 5 min]` (tests use milliseconds).

- [ ] **Step 1:** Write tests: `Handler_sees_only_the_message_tenants_rows` (Review Focus 1: two messages for A then B on one consumer with prefetch 1; each handler counts customers; counts match the tenant); `Duplicate_message_id_is_handled_once`; `Failing_handler_retries_then_succeeds` (fails twice, succeeds third; one inbox row; side effect once); `Always_failing_handler_ends_in_parking_queue_after_three_retries`; `Handler_failure_rolls_back_its_db_writes`; `Message_without_tenant_header_is_parked`.
- [ ] **Step 2:** Run → FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run → PASS.
- [ ] **Step 5:** Commit `feat(messaging): consumer host with tenant scope, inbox idempotency and retries`.

---

### Task 10: Redis cache, distributed locks and rate limits

**Files:**
- Create: `src/DealerPlatform.Caching/DealerPlatform.Caching.csproj`, `RedisKeys.cs`, `TenantSettingsCache.cs`, `DistributedLock.cs`, `RateLimiter.cs`, `CacheInvalidation.cs`
- Test: `tests/DealerPlatform.Platform.Tests/Caching/CachingTests.cs`

**Interfaces:**
- Produces: `RedisKeys` — `Tenant(Guid tenantId, string suffix)` → `dp:{env}:t:{tenantId:N}:{suffix}`; `Global(string suffix)` → `dp:{env}:g:{suffix}`. `env` from `Redis:Environment` (default `dev`).
- Produces: `ITenantSettingsCache { Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct); Task InvalidateAsync(Guid tenantId, CancellationToken ct); }` — snapshot = tenant status, `TenantSetting` key/values, enabled `FeatureFlag` modules; read-through from SQL (as the tenant), TTL 10 min; `InvalidateAsync` deletes the key and publishes on channel `dp:{env}:invalidate` so other processes drop their in-memory copy (in-memory L1 TTL 30 s).
- Produces: `IDistributedLock { Task<ILockHandle?> TryAcquireAsync(string key, TimeSpan ttl, CancellationToken ct); }` — `SET key token NX PX ttl`; release via Lua compare-and-delete; `ILockHandle.ExtendAsync(TimeSpan)` via Lua compare-and-pexpire; when Redis is unreachable `TryAcquireAsync` throws `LockUnavailableException` (fail closed, Review Focus 4).
- Produces: `IRateLimiter { Task<RateLimitResult> HitAsync(string key, int limit, TimeSpan window, CancellationToken ct); }` — fixed window `INCR` + `PEXPIRE` on first hit; `RateLimitResult(bool Allowed, int Remaining, TimeSpan RetryAfter)`; when Redis is unreachable returns `Allowed = true` and logs a warning (fail open, Review Focus 4).
- Redis connection: singleton `IConnectionMultiplexer` from `Redis:ConnectionString`, `AbortOnConnectFail = false`.

- [ ] **Step 1:** Write tests: `Settings_read_through_and_cached`; `Invalidate_drops_cache_in_other_instance` (two cache instances; invalidate on one, the other reloads within 1 s); `Lock_is_exclusive_until_released`; `Lock_release_by_non_owner_has_no_effect`; `Lock_expires_after_ttl`; `Rate_limiter_blocks_after_limit_and_resets`; `Redis_down_settings_fall_back_to_sql`; `Redis_down_lock_throws_LockUnavailableException`; `Redis_down_rate_limiter_allows`; `Keys_are_tenant_prefixed_and_have_ttl`. (Redis-down tests use a multiplexer pointed at a closed port.)
- [ ] **Step 2:** Run → FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run → PASS.
- [ ] **Step 5:** Commit `feat(caching): tenant settings cache, distributed locks and rate limits`.

---

### Task 11: Identity accounts (ASP.NET Core Identity)

**Files:**
- Create: `src/DealerPlatform.Identity/DealerPlatform.Identity.csproj`, `IdentityAccount.cs`, `IdentityInvite.cs`, `AccountsDbContext.cs`, `IdentitySetup.cs`, `InviteService.cs`, `PasswordPolicy.cs`
- Create: migrations for `AccountsDbContext` in `src/DealerPlatform.Identity/Migrations/` plus a `PlatformDbContext` migration `IdentityLinkProcs` (grants)
- Create: `src/DealerPlatform.Data/Sql/Repeatable/108_usp_create_invite.sql`, `109_usp_accept_invite_link.sql`; a frozen script `006_identity_role.sql` creating role `dp_identity` (new frozen script, hash added)
- Modify: `DatabaseMigrator` (migrates `AccountsDbContext` after `PlatformDbContext`, before repeatables)
- Test: `tests/DealerPlatform.Platform.Tests/Identity/IdentityTests.cs`

**Interfaces:**
- **Separate store, separate login.** Accounts live in schema `identity`, which is global and not under RLS. The `AccountsDbContext` migration inserts `security.TableAccess` rows for every `identity` table — `None` for account tables; `ProcOnly` for `identity.Invite`, which carries a `TenantId` and is therefore also added to `security.RlsExclusion` (update the coverage test's routing/exclusion allow-list and `usp_RebuildTenantPolicies`' tenant-schema check to accept it) and is reachable only by a new role `dp_identity` (full DML on `identity.*`, nothing else, plus EXECUTE on `platform.usp_AcceptInviteLink`). The API uses connection string `ConnectionStrings:Identity` for `AccountsDbContext`. `dp_app` and `dp_platform` have no access to `identity.*`.
- `IdentityAccount : IdentityUser<Guid>` (table `identity.Account`) plus `bool IsPlatformOperator`, `DateTime CreatedAt`. Standard Identity tables mapped into schema `identity` (`AccountClaim`, `AccountLogin`, `AccountToken`; no role tables — authorization stays in `platform`). `NormalizedEmail` is unique (one account per email platform-wide); one account links to at most one `platform.User` (enforced by `platform.IdentityRoute`'s primary key on the subject). Product decision recorded: a person working for two dealer groups uses two email addresses.
- The link: `platform.User.IdentityProviderSubject` = the account `Id` (`"D"` format, lower-case). Existing `usp_ResolveIdentity` keeps working unchanged.
- Identity options: password ≥ 12 chars, require digit, upper, lower, non-alphanumeric; lockout after 5 failures for 15 min (also for new users); `RequireConfirmedEmail = true`; `SignIn.RequireConfirmedAccount = true`; tokens via the default data-protection providers; authenticator (TOTP) tokens enabled; `SecurityStampValidatorOptions.ValidationInterval = 60 s`. Authenticator keys and recovery codes are protected at rest (`ProtectPersonalData = true`) through ASP.NET Core Data Protection, whose key ring is stored in `identity.DataProtectionKey` (`PersistKeysToDbContext<AccountsDbContext>`) and encrypted at rest by an `IXmlEncryptor` that wraps keys with Task 5's `IKeyEncryptionKeyProvider`. The same key ring protects the sign-in cookies, so every API instance shares it.
- `IdentityInvite` (table `identity.Invite`): `Id`, `TokenHash VARBINARY(32)` (SHA-256 of the raw token, unique), `TenantId`, `UserId`, `Email`, `ExpiresAt` (7 days), `UsedAt NULL`.
- `identity.usp_CreateInvite @UserId UNIQUEIDENTIFIER, @RawToken VARBINARY(32) OUTPUT` (repeatable `108`): runs with the caller's tenant context (throws 50040 if none), checks the user exists in that tenant, is `Invited` and has no subject, generates 32 random bytes, stores the hash, returns the raw token once. EXECUTE to `dp_app` (listed in `ProcAccess`) and `dp_platform`; ownership chaining lets it write `identity.Invite` without `dp_app` having table access.
- `platform.usp_AcceptInviteLink @InviteId, @AccountId` (repeatable `109`): EXECUTE to `dp_identity` only; requires no tenant context, sets session context read-only to the invite's tenant (connection must be disposed afterwards), sets `User.IdentityProviderSubject` and `Status = Active`, marks the invite used. Throws 50046 if the invite is expired, used, or the user already has a subject.
- `InviteService.AcceptAsync(string rawTokenBase64Url, string password, CancellationToken ct)` → creates the `IdentityAccount` (email from the invite, `EmailConfirmed = true` because the invite link proves the address), then calls `usp_AcceptInviteLink`; all in one logical operation (account creation is rolled back if linking fails).
- Platform operators: accounts with `IsPlatformOperator = true` and no `platform.User` link, created only by the migrator CLI (`--create-operator <email>`, password read from environment variable `DEALERPLATFORM_OPERATOR_PASSWORD`), never through the API.
- Email delivery: `IAccountEmailSender` (interface; Plan 3 adds real providers). This plan ships `LoggingAccountEmailSender` that logs only the message kind and recipient domain, and a test double that captures links.

- [ ] **Step 1:** Write `IdentityTests`: `App_login_cannot_read_identity_schema` (229); `Platform_login_cannot_read_identity_schema`; `Invite_then_accept_creates_account_and_links_user` (`usp_ResolveIdentity` now returns the user); `Invite_token_is_single_use`; `Expired_invite_is_rejected`; `Invite_for_user_in_other_tenant_is_rejected` (as tenant A, create invite for B's user id → 50041/50040-style error); `Duplicate_email_account_rejected`; `Weak_password_rejected`; `Lockout_after_five_failures`; `Authenticator_key_stored_protected` (raw column value ≠ the key returned to the user); `Data_protection_keys_are_encrypted_at_rest` (stored XML contains no plain `<masterKey>` value); `Invite_table_unreadable_by_app_login_but_proc_works`; `Create_operator_cli_creates_operator_account`.
- [ ] **Step 2:** Run `--filter IdentityTests` → FAIL.
- [ ] **Step 3:** Implement. `AccountsDbContext` uses its own migrations history table `identity.__AccountsMigrationsHistory`. Add the `dp_identity` test login to `SqlServerFixture` (`IdentityConnectionString`).
- [ ] **Step 4:** Run `dotnet test` → PASS; `has-pending-model-changes` clean for both contexts; `ScriptRuleTests` updated with the new frozen hash.
- [ ] **Step 5:** Commit `feat(identity): ASP.NET Core Identity account store, invites and operator accounts`.

---

### Task 12: API host, cookie sign-in, MFA and tenant resolution

**Files:**
- Create: `src/DealerPlatform.Api/DealerPlatform.Api.csproj`, `Program.cs`, `Hosting/*`, `Auth/AuthSetup.cs`, `Auth/AccountEndpoints.cs`, `Auth/TenantResolutionMiddleware.cs`, `Auth/RequestTenantContext.cs`, `Auth/IdentityResolver.cs`, `Endpoints/MeEndpoints.cs`
- Create: `tests/DealerPlatform.Testing/TestSignIn.cs`
- Test: `tests/DealerPlatform.Platform.Tests/Api/AuthTests.cs`

**Interfaces:**
- **Cookie sign-in for the staff SPA** (same site as the API): Identity application cookie `__Host-dp` — `HttpOnly`, `Secure`, `SameSite=Strict`, 8 h sliding expiration, `SecurityStamp` revalidated every 60 s; antiforgery required on all state-changing requests (header `X-CSRF-TOKEN`, token from `GET /api/account/antiforgery`). API calls return 401/403 problem details instead of redirects.
- **MFA is mandatory for staff** (spec 5.4): an account without an enrolled authenticator signs in to a restricted state that can only reach the enrollment endpoints; every other endpoint returns 403 `type` `https://dealer-platform/errors/mfa-enrollment-required`. With an authenticator, sign-in requires the TOTP code (or a recovery code).
- Account endpoints (`/api/account`): `POST login {email, password}` → `200 {requiresTwoFactor}` / `423` locked; `POST login/2fa {code, rememberMachine:false}`; `POST login/recovery {code}`; `POST logout`; `POST invites/accept {token, password}`; `GET authenticator` (shared key + `otpauth://` URI, only in the restricted state or for re-enrollment) and `POST authenticator/verify {code}` → returns 10 recovery codes once; `POST password/forgot {email}` (always `202`, no account enumeration) and `POST password/reset {email, token, newPassword}`; `GET antiforgery`. Rate-limited per IP and per email with Task 10's `IRateLimiter` (10 attempts / 15 min).
- `TenantResolutionMiddleware` (after authentication): account id (`ClaimTypes.NameIdentifier`) → `IdentityResolver.ResolveAsync(subject)` → `platform.usp_ResolveIdentity` on the app login with no tenant context, cached in Redis 60 s → `(TenantId, UserId)`. Then, as that tenant: user status and tenant status (tenant snapshot from `ITenantSettingsCache`, user status cached 60 s, decisions via injected `TimeProvider`). Operators (`IsPlatformOperator`) skip this and get no tenant unless impersonating (Task 14). Unknown link, disabled user or tenant not `Active`/`Trial` → 403 `https://dealer-platform/errors/tenant-access-denied`. Sets scoped `RequestTenantContext : ITenantContext, ICorrelationContext, IRequestInfo`.
- Hosting: `CorrelationMiddleware` (`X-Correlation-Id`), problem details, `/health/live`, `/health/ready` (SQL app login, identity login, RabbitMQ, Redis), JSON logging with scope fields `TenantId`, `UserId`, `CorrelationId`. Data Protection uses the shared key ring from Task 11.
- `GET /api/me` → `{ tenantId, userId, email, displayName, rooftops: [{ rooftopId, name, roles: [...] }] }`.
- `TestSignIn` (test helper): creates a tenant user + linked account with a known password and enrolled authenticator, signs in through the real endpoints (computing the TOTP from the shared key), and returns an `HttpClient` carrying the cookie and antiforgery header.

- [ ] **Step 1:** Write `AuthTests` (WebApplicationFactory over the fixture containers): `Me_returns_tenant_user_and_rooftops`; `Anonymous_is_401`; `Wrong_password_is_401_and_counts_toward_lockout`; `Locked_account_returns_423`; `Password_alone_does_not_grant_access_when_authenticator_enrolled`; `Account_without_authenticator_is_restricted_to_enrollment`; `Enrollment_then_2fa_sign_in_works_and_recovery_codes_work_once`; `Forgot_password_never_reveals_account_existence`; `Password_reset_invalidates_existing_cookies` (security stamp); `Disabled_user_is_refused_within_60_seconds` (Review Focus 3: disable via admin, advance `TimeProvider` 61 s, next request 403); `Suspended_tenant_is_refused`; `State_change_without_antiforgery_is_rejected`; `Correlation_id_is_echoed_and_generated`; `Ready_health_reports_all_dependencies`; `Users_of_tenant_A_never_see_tenant_B`.
- [ ] **Step 2:** Run → FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run → PASS.
- [ ] **Step 5:** Commit `feat(api): host, cookie sign-in with mandatory MFA, tenant resolution and health checks`.

---

### Task 13: Permissions and rooftop authorization


**Files:**
- Create: `src/DealerPlatform.Api/Authorization/PermissionService.cs`, `PermissionRequirement.cs`, `RooftopScope.cs`
- Test: `tests/DealerPlatform.Platform.Tests/Api/AuthorizationTests.cs`

**Interfaces:**
- Produces: `IPermissionService.GetAsync(Guid userId, CancellationToken ct)` → `UserPermissions` = map rooftopId → set of permission codes (from `UserRooftopRole` → `RolePermission` → `Permission`), cached in Redis 5 min under `t:{tenant}:perm:{userId}`; evicted by `IPermissionService.InvalidateAsync(userId)`, which a hook calls whenever `UserRooftopRole` or `RolePermission` rows change in a save (register a small `SaveChangesInterceptor` in the Api that collects affected user ids and invalidates after commit).
- Produces: endpoint filter `RequirePermission(string code)` — 403 unless the user holds `code` at the request's rooftop. The rooftop comes from route value `rooftopId`; endpoints without one require the permission at any rooftop.
- Produces: `IRooftopScope { IReadOnlySet<Guid> AllowedRooftops(string permission); }` (scoped) and `IQueryable<T> WhereAllowedRooftop<T>(this IQueryable<T> q, IRooftopScope scope, string permission) where T : RooftopEntity`.
- Test-only endpoints registered by the factory: `GET /test/rooftops/{rooftopId}/deals` with `RequirePermission("deal.desk")` and `GET /test/customers` with `RequirePermission("customer.read")`.

- [ ] **Step 1:** Write `AuthorizationTests`: `Salesperson_at_A_is_403_on_rooftop_B`; `Group_admin_allowed_on_both_rooftops`; `Missing_permission_is_403`; `Role_change_takes_effect_on_next_request` (remove the role, call again → 403, no waiting for TTL); `WhereAllowedRooftop_filters_rows`.
- [ ] **Step 2:** Run → FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run → PASS.
- [ ] **Step 5:** Commit `feat(api): permission and rooftop authorization`.

---

### Task 14: Operator console — onboarding, support and impersonation

**Files:**
- Create: `src/DealerPlatform.Data/Sql/Repeatable/105_usp_create_tenant.sql`, `106_usp_set_tenant_status.sql`, `107_usp_set_feature_flag.sql`; migration `OperatorProcs` (grants EXECUTE to `dp_platform`)
- Create: `src/DealerPlatform.Api/Endpoints/OpsEndpoints.cs`
- Test: `tests/DealerPlatform.Platform.Tests/Api/OpsTests.cs`

**Interfaces:**
- `platform.usp_CreateTenant @Name, @PlanCode, @RooftopName, @DealerCode, @TimeZone, @AdminEmail, @AdminDisplayName, @TenantId UNIQUEIDENTIFIER OUTPUT` — requires `SESSION_CONTEXT(N'TenantId') IS NULL` (throw 50045 otherwise); generates the tenant id, sets it into session context read-only (so this connection is bound to the new tenant and must be disposed afterwards), inserts `Tenant` (`Trial`), `Rooftop`, `Subscription` for the plan, `FeatureFlag` rows for the plan's modules, runs `usp_ProvisionTenantRoles`, inserts the admin `User` (`Invited`, no subject), assigns the `GroupAdmin` role at the rooftop, and creates an invite via `identity.usp_CreateInvite`, returning `@InviteToken VARBINARY(32) OUTPUT`. EXECUTE to `dp_platform` only. The ops endpoint emails the invite link through `IAccountEmailSender`.
- `platform.usp_SetTenantStatus @Status` and `platform.usp_SetFeatureFlag @Module, @Enabled` — act on the session's tenant; EXECUTE to `dp_platform` only. Both write an `AuditLog` row.
- Operators are signed-in accounts with `IsPlatformOperator = true` (Task 11; MFA mandatory like everyone else; the cookie principal carries claim `dp:operator = true`) and use the `ConnectionStrings:Platform` (`dp_platform`) login. Ops endpoints (all 403 for non-operators, all audited with `Action = "Ops:{operation}"`):
  - `GET /ops/tenants` — list (dp_platform's tenant filter).
  - `POST /ops/tenants` — body → `usp_CreateTenant`; returns `201` with the tenant id.
  - `POST /ops/tenants/{tenantId}/status`, `/feature-flags`, `/site-domains/{id}/verify` (`usp_VerifySiteDomain`), `/inbound-addresses` (`usp_AssignInboundAddress`), `/users/{userId}/invite` (re-send an invite via `identity.usp_CreateInvite`).
  - Impersonation: header `X-Impersonate-Tenant: {tenantId}` on any `/api/*` request by an operator → the request runs as that tenant on the platform login with `UserId` = null; an `AuditLog` row `Action = "Impersonate"` with the operator's subject in `AfterJson` is written in that tenant for every impersonated request.
- Invalidate `ITenantSettingsCache` after status or feature-flag changes.

- [ ] **Step 1:** Write `OpsTests`: `Non_operator_gets_403_on_ops`; `Create_tenant_provisions_rooftop_roles_admin_and_flags`; `Created_admin_can_accept_invite_and_sign_in` (capture the emailed link, accept, enroll authenticator, then `/api/me` works); `Suspend_tenant_blocks_its_users`; `Feature_flag_change_visible_immediately`; `Impersonated_request_reads_tenant_data_and_is_audited`; `App_login_cannot_execute_operator_procs` (229); `Create_tenant_refuses_connection_with_tenant_context` (50045).
- [ ] **Step 2:** Run → FAIL.
- [ ] **Step 3:** Implement; migration inserts nothing into `ProcAccess` (these are not app procs) and grants `EXECUTE` to `dp_platform` from the repeatable script, like Plan 1's routing procs.
- [ ] **Step 4:** Run `dotnet test` → PASS.
- [ ] **Step 5:** Commit `feat(api): operator console for onboarding, support and impersonation`.

---

### Task 15: Workers host, real-time notifications and end-to-end flow

**Files:**
- Create: `src/DealerPlatform.Workers/DealerPlatform.Workers.csproj`, `Program.cs`, `Handlers/RealtimeNotificationHandler.cs`
- Create: `src/DealerPlatform.Api/Realtime/NotificationsHub.cs`
- Modify: `src/DealerPlatform.Api/Program.cs` (SignalR + Redis backplane)
- Test: `tests/DealerPlatform.Platform.Tests/EndToEnd/EndToEndTests.cs`

**Interfaces:**
- `NotificationsHub` at `/hubs/notifications` (authenticated with the same Identity cookie; WebSocket origin checked). On connect, adds the connection to groups `t:{tenantId}` and `u:{userId}` from `RequestTenantContext`. Clients call nothing; the server sends `notify(type, payload)`.
- SignalR uses the Redis backplane (`AddStackExchangeRedis`, channel prefix `dp:{env}:signalr`) so the Workers process can send via `IHubContext<NotificationsHub>` resolved with `AddSignalR().AddStackExchangeRedis(...)` without hosting the hub endpoint.
- `RealtimeNotificationHandler : IIntegrationEventHandler` — `Name = "realtime"`, bindings `crm:crm.lead.*`, `crm:crm.opportunity.*`, `sales:sales.deal.*`; sends to group `t:{TenantId}` (and `u:{assignedUserId}` when the payload carries `assignedUserId`). It writes no DB rows beyond the inbox.
- `DealerPlatform.Workers/Program.cs`: generic host running `OutboxRelay` and `ConsumerHost` with all registered handlers; same configuration keys as the API.

- [ ] **Step 1:** Write `EndToEndTests`: `Lead_event_reaches_tenant_clients_within_10_seconds` (API-side context enqueues `crm.lead.received` in a transaction for tenant A → relay → RabbitMQ → realtime handler → a SignalR client signed in as A (via `TestSignIn`) receives `notify`; a client signed in as B receives nothing within the same window); `Rolled_back_change_sends_nothing`; `Workers_host_starts_and_stops_cleanly`.
- [ ] **Step 2:** Run → FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `dotnet test` (whole solution) → PASS.
- [ ] **Step 5:** Commit `feat: workers host, real-time notifications and end-to-end event flow`.

---

### Task 16: Azure Key Vault key-encryption-key provider (user decision, 2026-12-05)

The user chose Azure Key Vault to hold the production key-encryption key (KEK). It wraps the per-tenant data keys (`platform.TenantDataKey`, scope `tenant:{id:N}`) and the Data Protection key ring (`identity.DataProtectionKey`, scope `dataprotection`), through the existing `IKeyEncryptionKeyProvider` (src/DealerPlatform.Security/Encryption/IKeyEncryptionKeyProvider.cs). Today only `LocalKeyEncryptionKeyProvider` exists, and it refuses Production. This task closes the release blocker.

**Files:**
- Create: `src/DealerPlatform.Security/Encryption/AzureKeyVaultKeyEncryptionKeyProvider.cs`, `src/DealerPlatform.Security/Encryption/IKeyVaultKeyClient.cs` (test seam) with its Azure implementation, `src/DealerPlatform.Security/Encryption/KeyEncryptionSetup.cs` (DI + options), `docs/operations/azure-key-vault.md`
- Modify: `src/DealerPlatform.Security/DealerPlatform.Security.csproj` (add `Azure.Security.KeyVault.Keys` and `Azure.Identity`, latest stable), `src/DealerPlatform.Api/Hosting/PlatformServices.cs`, `src/DealerPlatform.Migrator/OperatorAccounts.cs` (and any other host that registers `LocalKeyEncryptionKeyProvider` directly), `docs/superpowers/plans/2026-12-05-platform-services.md` (append this task under the existing ones)
- Test: `tests/DealerPlatform.Platform.Tests/Security/KeyVaultKekTests.cs`

**Configuration (section `Security:Kek`):**
- `Provider`: `"Local"` | `"AzureKeyVault"`. Outside Development/Test, `Local` is refused at startup (this follows the local-KEK allow-list from the final-review fix wave), and so is a missing provider. The error names the setting, never a value.
- `AzureKeyVault:KeyId`: the key URI, for example `https://<vault>.vault.azure.net/keys/<name>`. Unversioned means "use the current version".
- `AzureKeyVault:ManagedIdentityClientId`: optional; used for a user-assigned managed identity.
- `AzureKeyVault:RefreshInterval`: default 1 hour; how often the current key version is re-resolved.
- No vault names, tenant ids or secrets in committed appsettings. The repo is public.

**Crypto design (binding):**
- Key: an RSA 3072 key in Key Vault (`RSA` on Standard, or `RSA-HSM` on Premium/Managed HSM). Algorithm `RSA-OAEP-256` through `CryptographyClient.WrapKey` / `UnwrapKey`. The DEK never leaves the process unwrapped, and the private key never leaves Key Vault.
- Context binding, needed because RSA-OAEP has no AAD:
  - Wrap the 64-byte payload `dek(32) ‖ SHA-256(UTF-8("dp-kek-v1|" + Scope + "|" + KeyId))`.
  - On unwrap, check the length is exactly 64, recompute the hash for the supplied `DataKeyContext`, and compare with `CryptographicOperations.FixedTimeEquals`. A mismatch throws `CryptographicException`.
  - Zero the unwrapped payload buffer after copying out the DEK.
- `KekId`: the versioned key identifier (kid) that the wraps use. `DataKeyStore` reads `_kek.KekId` right after `Wrap` (DataKeyStore.cs:272-273). Choose one of these and justify it in the report:
  - make `Wrap` and `KekId` consistent under rotation, e.g. hold the current version and its client together and swap them atomically;
  - better, change the interface so `Wrap` returns the kid it actually used, and update every caller (DataKeyStore, KekXmlEncryptor, LocalKeyEncryptionKeyProvider, tests).
- Unwrap uses a `CryptographyClient` for the stored versioned kid, cached per kid, so data wrapped under older versions keeps working after rotation.
- Error mapping:
  - 404, or a kid that is not in the configured vault/key, → `CryptographicException`, the "unknown KEK" contract. Refuse a kid whose vault host or key name differs from the configured key's. This prevents redirecting unwraps to an attacker's vault.
  - Network, throttling (429) and 5xx errors stay transient. They must NOT be turned into `CryptographicException`, which callers treat as "not authentic". Let them surface as the Azure exception, or as a dedicated `KeyEncryptionUnavailableException`. Document what DataKeyStore and the Data Protection decryptor do with each.
- Auth: `DefaultAzureCredential` with interactive and browser credentials excluded and `ManagedIdentityClientId` applied when set. No client secrets in config.
- The calls are synchronous because the interface is. Set sensible Azure retry options (a few retries, short max delay). DEKs are already cached by DataKeyStore; note the expected call rate in the docs.

**Tests (all offline; the sandbox has no Azure access):**
- Use the `IKeyVaultKeyClient` seam with a fake backed by real in-process RSA 3072 keys and real OAEP-SHA256, supporting multiple versions.
- `Wrap_unwrap_round_trip`
- `Unwrap_with_wrong_scope_or_keyid_throws_CryptographicException`
- `Tampered_wrapped_key_throws`
- `Rotation_new_wraps_use_new_version_old_ones_still_unwrap`
- `KekId_matches_the_version_actually_used_during_rotation` (race-safety)
- `Kid_from_another_vault_or_key_is_refused`
- `Unknown_version_404_is_CryptographicException`
- `Transient_failure_is_not_CryptographicException`
- `Production_without_AzureKeyVault_provider_fails_startup`
- `Development_defaults_to_local_provider`
- `Data_protection_and_tenant_keys_work_through_key_vault_provider`: an end-to-end test with the fake wired into the API factory.
- An optional live test, `[SkippableFact]` or the equivalent, that runs only when env `DEALERPLATFORM_TEST_KEYVAULT_KEY_ID` is set. Skip cleanly otherwise.

**Docs (`docs/operations/azure-key-vault.md`):**
- Vault settings: soft-delete and purge protection ON (required), RBAC model.
- Roles: the app identity gets `Key Vault Crypto User` scoped to the key. Operators who rotate get `Key Vault Crypto Officer`.
- Key creation: RSA 3072 or RSA-HSM, a rotation policy, never disable or delete old versions while any ciphertext references them, and how to find references (`platform.TenantDataKey.KekId`, `identity.DataProtectionKey`).
- Config keys and local development: the `Local` provider.
- Network: a private endpoint is recommended.
- Expected call volume.

**Process:** TDD, then the full `dotnet test DealerPlatform.sln` green with 0 warnings. Commit: `feat(security): Azure Key Vault key-encryption-key provider`.
