# Real SMS and Email Delivery (Plan 4) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Texts and emails from the CRM reach customers. Texts go through each dealer group's Twilio subaccount and emails through its SendGrid subuser. Sends are at most once. There is a settings catalog with editable-by tiers, contract entitlements, and an operator-driven onboarding state machine.

**Architecture:**
- **Two-phase send.** A message is claimed into `Sending`, the provider is called with no transaction open, and the outcome is recorded in a second transaction. A reaper settles any message stuck in `Sending`.
- **Per-connection providers.** Provider plug-ins (`TwilioSmsProvider`, `SendGridEmailProvider`, plus the Logging stub) are resolved for each tenant and rooftop from encrypted `integration.ProviderConnection` rows.
- **Callbacks.** Provider callbacks arrive at route-keyed webhook URLs. They are verified with the connection's secret and translated into the CRM's existing inbound, consent and status logic.
- **Settings and onboarding.** Settings are resolved through a code catalog clamped by effective-dated entitlements. Onboarding is a per-step state machine that gates sending.

**Tech Stack:** .NET 10, ASP.NET Core minimal APIs, EF Core 10, SQL Server (RLS, security manifest), RabbitMQ outbox and consumers, the tenant job scheduler (`SchedulerHost`), xUnit with Testcontainers, and typed `HttpClient`s for Twilio, SendGrid and Azure DNS.

**Spec:** `docs/superpowers/specs/2026-12-06-messaging-providers-design.md`. Read it in full. Section numbers below (§) refer to it.

**Execution order:** 1, 2, 3, 4, 5, **10**, 6, 7, 8, 9, 11, 12, 13, 14, 15. Task 10 (onboarding) has no dependency on Tasks 6–9 and Task 6 needs its `IChannelLiveStatus`.

## Global Constraints

**Carried over from Plans 1–3:**
- RLS on `SESSION_CONTEXT('TenantId')`, composite tenant FKs, grants only through the `security.*` manifests and `usp_ApplyGrants`.
- Migrations are roll-forward only. Frozen `Sql/*.sql` is never edited; procedures and triggers live in `Sql/Repeatable` (`CREATE OR ALTER`). Each migration `Down` removes its manifest rows (see `Sql/README.md`).
- No PII in logs.
- Every update needs If-Match (412 on mismatch, 428 when missing).
- A rooftop outside the caller's scope returns 404.
- Events carry ids only.
- The repo is PUBLIC:
  - no secrets, vault names, domain names or tenant ids in committed config;
  - test credentials are obviously fake: never realistic `AC…`, `SK…` or `SG.` strings.

**Provider secrets:**
- They live only in `integration.ProviderConnectionSecret`, envelope-encrypted with purpose `integration.ProviderConnectionSecret.Credentials`. The AAD row id is the secret row's `Id`.
- They are never returned by any API, never written to the audit log, and never logged.
- Platform-level credentials come from Key Vault or config, never the DB: the Twilio parent account, the SendGrid parent key, Azure DNS and the shared parent domain.

**Provider HTTP:**
- Typed `HttpClient`s with timeouts of 10 s for sends and 30 s for Trust Hub, provisioning and lookups.
- No automatic retry on POST sends; retries are allowed on idempotent GETs.
- Fixed base URLs. Regions are an enum, never a free URL.

**Send rules:**
- Unknown outcomes are never auto-resent: `Failed` with reason `send-outcome-unknown`.
- STOP/HELP system texts are never blocked by the allowance.
- Spam-report suppressions are never cleared.
- Every SMS sets `ValidityPeriod` to the seconds left before the recipient's quiet hours (strictest zone, Plan 3 rules). The minimum is 60 s; below that, defer instead of sending.

**Allowance units:** SMS is counted in segments; email is counted one per message.

**Allowance thresholds:** one alert each at 80% and 100% per period.

**Other values:**
- Webhook replay window (SendGrid timestamp): 5 minutes.
- Connection secret cache: at most 5 minutes, keyed by (ConnectionId, SecretVersion).
- Rotated-out secret still accepted for webhook verification for 24 h.
- Reconciler interval: 15 min.
- Test containers request 4 CPUs (capped at the host's NCPU).

**Commits** end with:
```
Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>
Claude-Session: https://claude.ai/code/session_01EXwUJSfHAVhcEZtD4x7jAz
```

## Review Focus

1. **A status callback that arrives before the send's outcome transaction commits,** while the message is still `Sending` with no provider id yet. It must not be lost. Expect it to be applied once the outcome is recorded, or used by the reaper. *(Task 9 test `Status_callback_before_outcome_is_applied`.)*
2. **The same callback delivered twice** (Twilio and SendGrid both retry). Expect status, consent and notes applied once. *(Task 9 `Duplicate_status_callback_is_idempotent`, Task 11 `Duplicate_sendgrid_event_is_idempotent`.)*
3. **A callback signed with the previous auth token within 24 h of rotation.** Expect it to be accepted. After 24 h it is rejected with 404. *(Task 9 `Callback_signed_with_rotated_token_accepted_within_24h`.)*
4. **An entitlement that expires, or a channel set to not Live, in the middle of a campaign.** Expect the next batch to send nothing, with remaining recipients skipped as `channel-not-live` or `channel-not-entitled`. *(Task 6 `Gate_closes_mid_campaign`.)*
5. **Two batches racing across the allowance boundary.** Expect usage to never exceed the allowance by more than one message's units, with the 100% alert raised exactly once. *(Task 7 `Concurrent_sends_at_boundary_alert_once`.)*

---

## File Structure

New folders and what each is responsible for:

- `src/DealerPlatform.Data/Integration/ProviderConnection.cs`, `ProviderConnectionSecret.cs`, `ProviderSender.cs`, `ProviderWebhookRoute.cs`, `MessagingOnboarding.cs`: entities.
- `src/DealerPlatform.Data/Platform/TenantEntitlement.cs`: entity.
- `src/DealerPlatform.Data/Crm/MessageUsage.cs`, `ConsentEvidence.cs`: entities.
- `src/DealerPlatform.Settings/` (new project, referenced by Crm and Api):
  - `SettingDefinition.cs`, `SettingsCatalog.cs`, `SettingsService.cs`;
  - `EntitlementService.cs`, `EffectiveSettings.cs`.
- `src/DealerPlatform.Crm/Messaging/Sending/`:
  - `SendClaim.cs`, `MessageSender.cs` (the two-phase flow);
  - `SendReaperJobHandler.cs`, `ProviderFailure.cs`, `SmsSegments.cs`.
- `src/DealerPlatform.Crm/Messaging/Providers/`:
  - `IMessagingProviderResolver.cs`, `ProviderConnectionContext.cs`, `ConnectionSecretReader.cs`, `LoggingProviders` (moved).
- `src/DealerPlatform.Crm/Messaging/Twilio/`:
  - `TwilioClient.cs`, `TwilioSmsProvider.cs`, `TwilioSignature.cs`;
  - `TwilioCallbackTranslator.cs`, `TwilioProvisioning.cs`.
- `src/DealerPlatform.Crm/Messaging/SendGrid/`:
  - `SendGridClient.cs`, `SendGridEmailProvider.cs`, `SendGridSignature.cs`;
  - `SendGridEventTranslator.cs`, `SendGridProvisioning.cs`.
- `src/DealerPlatform.Crm/Messaging/Usage/`: `UsageMeter.cs`, `AllowanceGate.cs`.
- `src/DealerPlatform.Crm/Onboarding/`:
  - `OnboardingService.cs`, `OnboardingSteps.cs`;
  - `OnboardingReconcilerJobHandler.cs`, `IDnsZoneClient.cs`, `AzureDnsZoneClient.cs`.
- `src/DealerPlatform.Api/Endpoints/Settings/SettingsEndpoints.cs`.
- `src/DealerPlatform.Api/Endpoints/Ops/`: `OpsSettingsEndpoints.cs`, `OpsConnectionEndpoints.cs`, `OpsOnboardingEndpoints.cs`.
- `src/DealerPlatform.Api/Endpoints/Crm/ProviderWebhookEndpoints.cs`.
- Tests:
  - `tests/DealerPlatform.Crm.Tests/Messaging/` (Sending, Twilio, SendGrid, Usage);
  - `tests/DealerPlatform.Crm.Tests/Onboarding/`;
  - `tests/DealerPlatform.Platform.Tests/Settings/`;
  - fake provider HTTP handlers in `tests/DealerPlatform.Testing.Api/FakeProviders/`.

---

### Task 1: Two-phase send (claim → provider → outcome)

**Files:**
- Create: `src/DealerPlatform.Crm/Messaging/Sending/MessageSender.cs`, `SendClaim.cs`, `ProviderFailure.cs`
- Modify:
  - `src/DealerPlatform.Data/Crm/Enums.cs` (`DeliveryStatus` gains `Sending`);
  - `src/DealerPlatform.Data/Crm/Message.cs`;
  - `src/DealerPlatform.Crm/Messaging/MessageService.cs` (`SendQueuedAsync` becomes a thin wrapper);
  - the `crm-messages` consumer handler and `MessageSendJobHandler`.
- Migration: `CrmTwoPhaseSend`
- Test: `tests/DealerPlatform.Crm.Tests/Messaging/Sending/TwoPhaseSendTests.cs`

**Interfaces:**
- Produces:
  - `enum ProviderFailureKind { Transient, Permanent, OptedOut, Expired }`.
  - `sealed class ProviderSendException(ProviderFailureKind kind, string code) : Exception`. `code` is a short slug such as `twilio-21610` and never contains PII.
  - `Message` gains `int SendAttempt`, `DateTime? SendingStartedAt`, `DateTime? SendLeaseUntil` (all `datetime2(3)`) and `byte[]? BodyHash` (SHA-256 of the body, set at claim).
  - `MessageSender.ClaimAsync(PlatformDbContext db, Guid messageId, CancellationToken ct) → Task<SendClaim?>` runs in its own transaction and commits. It returns null when the message is not `Queued`. It runs the existing consent and quiet-hours decision first; deferral and denial behave as today.
  - `MessageSender.SendClaimedAsync(SendClaim claim, CancellationToken ct) → Task<SendOutcome>` calls the provider with no transaction open, then calls `RecordOutcomeAsync`.
  - `MessageSender.RecordOutcomeAsync(PlatformDbContext db, Guid messageId, int attempt, ProviderSendResult? result, ProviderSendException? failure, CancellationToken ct)` records the outcome in its own transaction. It applies only if `SendAttempt == attempt` and the status is `Sending`.
  - The lease length is set by `SendOptions.LeaseDuration`, default 5 min.
- The side effects that run before the provider call today (`Conversations.TouchAsync`, first-response recording) move into the claim transaction unchanged.

- [ ] **Step 1: Write the failing tests**
  - `Claim_moves_queued_to_sending_and_commits`. After the claim, a separate context sees `Sending`, `SendAttempt == 1`, a non-null `SendingStartedAt` and a `BodyHash` of 32 bytes.
  - `Commit_failure_after_provider_does_not_resend`:
    - use a fake provider that counts calls and a `RecordOutcomeAsync` that throws once;
    - redeliver the consumer message;
    - assert the provider was called once and the message is still `Sending`.
  - `Transient_failure_requeues_with_attempt_kept`. `ProviderSendException(Transient)` puts the message back in `Queued` with `SendAttempt == 1`, and the consumer path retries.
  - `Permanent_failure_fails_with_code`. The message becomes `Failed`, and the timeline note carries the code.
  - `OptedOut_failure_records_provider_optout`. Kind `OptedOut` creates a `ContactConsent` OptOut with Source `provider-optout`, which is Dealer-captured (Task 8 adds the column; until then assert on Source only).
  - `Stale_outcome_for_old_attempt_is_ignored`.
- [ ] **Step 2:** Run `dotnet test tests/DealerPlatform.Crm.Tests --filter TwoPhaseSendTests`. Expected: FAIL to compile.
- [ ] **Step 3:** Implement. The migration adds the columns. `Sending` is a string enum value, so the stored column needs no check change; verify there is no CHECK on DeliveryStatus.
- [ ] **Step 4:** Run the filter, then the full Messaging, Process, Appointment and Campaign tests. Expected: PASS.
- [ ] **Step 5:** Commit `feat(crm): two-phase message send (claim, provider, outcome)`.

### Task 2: Reaper, quiet-hours claim rules and system texts

**Files:**
- Create: `src/DealerPlatform.Crm/Messaging/Sending/SendReaperJobHandler.cs`
- Modify:
  - `ISmsProvider.cs`, `IEmailProvider.cs` (add lookup);
  - `LoggingSmsProvider.cs`, `LoggingEmailProvider.cs`;
  - `src/DealerPlatform.Crm/Handlers/SystemSmsHandler.cs`;
  - `src/DealerPlatform.Data/Crm/SystemSmsRequest.cs` (claim/lease columns).
- Migration: `CrmSendReaper`
- Test: `tests/DealerPlatform.Crm.Tests/Messaging/Sending/ReaperTests.cs`

**Interfaces:**
- Consumes Task 1.
- Produces:
  - `abstract record SendLookupResult`, with `Found(string ProviderMessageId)`, `NotFound`, `Unknown`.
  - `sealed record SendLookup(Guid MessageId, string From, string To, byte[] BodyHash, DateTime SentAfterUtc, DateTime SentBeforeUtc)`.
  - `ISmsProvider.LookupAsync(ProviderConnectionContext connection, SendLookup lookup, CancellationToken ct) → Task<SendLookupResult>`, with the same method on `IEmailProvider`. Task 6 adds the `connection` parameter to the send methods too; in this task pass `ProviderConnectionContext.None`.
  - The job kind is `crm.message.reap`. It runs every minute for each tenant that has `Sending` rows past their lease. It is scheduled by the claim when it sets the lease (DueAt = `SendLeaseUntil`).
- Reaper rules (§7.1): a callback already applied settles the message. Otherwise:
  - `Found` → `Sent` (store the provider id);
  - `NotFound`, once `now > SendLeaseUntil + SendOptions.LookupGrace` (default 10 min) → `Queued` (resend allowed);
  - `Unknown`, or `NotFound` within the grace → wait. When the grace has passed with no result: `Failed` (`send-outcome-unknown`) plus a timeline note.
- At claim, if the decision is Deferred (quiet hours), the message is deferred, never sent; this already works for Automated and Marketing. Transactional sends that cross into quiet hours at claim keep failing (Plan 3 behaviour); `ValidityPeriod` in Task 9 covers the provider queue.
- System texts: `SystemSmsRequest` gains `SendAttempt`, `SendingStartedAt`, `SendLeaseUntil` and `ProviderMessageId`. `SystemSmsHandler` runs the claim, then the provider, then the outcome, using the same `MessageSender` primitives through an `ISendTarget` abstraction or a parallel small method. That is the builder's choice, but the outcome must be recorded in a separate transaction from the claim.

- [ ] **Step 1: Write the failing tests**
  - `Reaper_found_marks_sent`.
  - `Reaper_not_found_after_grace_requeues`.
  - `Reaper_unknown_after_grace_fails_with_note`. Reason `send-outcome-unknown`, with exactly one Activity note.
  - `Reaper_ignores_message_settled_by_callback`.
  - `System_text_commit_failure_does_not_resend`. This mirrors Task 1's test for STOP confirmations.
- [ ] **Step 2:** Run the filter `ReaperTests`. Expected: FAIL.
- [ ] **Step 3:** Implement. The Logging providers record sends in memory per host, so their lookup returns `Found` or `NotFound`. Register the job kind in `AddCrmWorkers`.
- [ ] **Step 4:** Run the filter, then the full Crm suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(crm): send reaper and two-phase system texts`.

### Task 3: Settings catalog and tiered writes

**Files:**
- Create:
  - project `src/DealerPlatform.Settings/`, containing `SettingDefinition.cs`, `SettingsCatalog.cs`, `SettingsService.cs`;
  - `src/DealerPlatform.Api/Endpoints/Settings/SettingsEndpoints.cs`;
  - `src/DealerPlatform.Api/Endpoints/Ops/OpsSettingsEndpoints.cs`.
- Modify: `src/DealerPlatform.Data/Auditing/` (audit gains an actor tier and a reason); every Plan 3 reader of `TenantSetting` keeps working unchanged.
- Test: `tests/DealerPlatform.Platform.Tests/Settings/SettingsCatalogTests.cs`, `SettingsEndpointTests.cs`

**Interfaces:**
- Produces:
  - `enum SettingScope { Tenant, Rooftop, Both }`.
  - `enum EditableBy { Dealer, Operator, System }`.
  - `enum SettingType { String, Int, Bool, TimeOfDay, Enum, Email, PostalAddress }`.
  - `sealed record SettingDefinition(string Key, SettingType Type, string? Default, SettingScope Scope, EditableBy EditableBy, Func<string, EffectiveContext, string?>? Validate = null, IReadOnlyList<string>? EnumValues = null)`. `Validate` returns an error message or null. The catalog refuses any secret: no `IsSecret` flag exists, and keys matching `(?i)(secret|token|password|apikey)` throw at startup.
  - `SettingsCatalog.All : IReadOnlyDictionary<string, SettingDefinition>`.
  - `SettingsService.SetAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, string key, string value, EditableBy actorTier, string? reason, CancellationToken ct) → Task<SettingWriteResult>`. Possible results:
    - `Ok`;
    - `UnknownKey`;
    - `NotEditable` (actor tier below the definition's tier);
    - `WrongScope`;
    - `Invalid(string message)`;
    - `ReasonRequired`, when the actor tier is Operator and the reason is empty.
  - `SettingsService.GetEffectiveAsync(Guid tenantId, Guid? rooftopId, CancellationToken ct) → Task<IReadOnlyList<EffectiveSetting>>`, where `EffectiveSetting(string Key, string? Value, string Source, bool EditableByCaller)`. Source is one of `default`, `tenant`, `rooftop`, `entitlement-clamped`. Task 4 adds the clamping.
- Catalog contents, with exact key names:
  - Every existing Plan 3 key under its current name. Grep `TenantSetting` readers for the list: `QuietHoursStart`, `QuietHoursEnd`, `PostalAddress`, `CampaignAudienceScope`, `AppointmentReminderHours`, `AppointmentReminderTemplateId`, `LeadSlaMinutes`, `TimeZone`, and any others found. Tiers:
    - `CampaignAudienceScope`: Operator;
    - `TimeZone`: Operator;
    - the rest: Dealer.
  - New keys: `email.senderDisplayName` (Dealer, Rooftop), `sms.senderName` (Dealer, Both), `sms.campaignRatePerMinute` (Dealer, Rooftop, clamped by Task 15).
  - The quiet-hours validator keeps the Plan 3 clamp: 08:00–21:00, narrowing only.
- Endpoints:
  - `GET /api/settings?rooftopId=` and `PUT /api/settings/{key}` with body `{rooftopId?, value}`. Permission `crm.configure`; actor tier Dealer; If-Match on the setting's row version (create when absent, allowed without If-Match).
  - `GET /ops/tenants/{id}/settings`, `PUT /ops/tenants/{id}/settings/{key}` with body `{rooftopId?, value, reason}`. Actor tier Operator. Impersonating operators are refused (403).

- [ ] **Step 1: Write the failing tests**
  - `Catalog_contains_every_key_read_by_code`. Reflect over a list of the constants used in Plan 3 code; the builder adds a `SettingKeys` static class and makes existing code use it.
  - `Catalog_refuses_secret_like_keys`.
  - `Dealer_cannot_write_operator_setting`.
  - `Operator_write_requires_reason`.
  - `Rooftop_value_overrides_tenant_then_default`.
  - `Unknown_key_rejected_400`.
  - `Quiet_hours_cannot_widen`.
  - `Audit_records_tier_and_reason`.
- [ ] **Step 2:** Run the filters `SettingsCatalogTests` and `SettingsEndpointTests`. Expected: FAIL.
- [ ] **Step 3:** Implement. `TenantSettingsCache` invalidation runs after a write, using the existing mechanism.
- [ ] **Step 4:** Run the filters, then the full suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(settings): settings catalog with editable-by tiers`.

### Task 4: Entitlements

**Files:**
- Create: `src/DealerPlatform.Data/Platform/TenantEntitlement.cs`, `src/DealerPlatform.Settings/EntitlementService.cs`, `EffectiveSettings.cs`
- Modify: `OpsSettingsEndpoints.cs`, `SettingsService.GetEffectiveAsync`
- Migration: `PlatformEntitlements` (table, manifest `TableAccess` for dp_app `Read`; writes go only through the ops path, as dp_platform)
- Test: `tests/DealerPlatform.Platform.Tests/Settings/EntitlementTests.cs`

**Interfaces:**
- Produces:
  - `TenantEntitlement : TenantEntity, IAudited` with `Guid? RooftopId`, `string Key`, `string Value`, `DateTime EffectiveFrom`, `DateTime? EffectiveTo`, `string ContractRef`, `string Reason` and a row version.
  - `EntitlementCatalog.All`: key definitions with `Type` and `Default`. The keys and defaults:
    - `sms.included` = false;
    - `email.included` = false;
    - `sms.monthlyAllowance` = 0 (segments);
    - `email.monthlyAllowance` = 0;
    - `sms.numbersPerRooftop` = 1;
    - `allowance.blockEssential` = false;
    - `sms.separateSubaccount` = false;
    - `sms.campaignPerRooftop` = false;
    - `sms.allowThirdPartyLeadConsent` = false.
  - `EntitlementService.GetAsync(Guid tenantId, Guid? rooftopId, string key, DateTime asOfUtc, CancellationToken ct) → Task<string>` resolves the rooftop row whose period contains `asOfUtc`, then the tenant row, then the default.
  - `EntitlementService.GrantAsync(db, tenantId, rooftopId, key, value, effectiveFrom, effectiveTo, contractRef, reason, ct) → Task<EntitlementWriteResult>`. Results: `Ok`, `UnknownKey`, `Overlap`, `Invalid`.
  - `EntitlementService.EndAsync(db, entitlementId, endAt, reason, ct)` sets `EffectiveTo` and is used by the Task 8 kill switch.
  - `EffectiveSettings.SmsEnabledAsync` and `EmailEnabledAsync` return `included && (dealer setting sms.enabled ?? true)`. Add the Dealer settings `sms.enabled` and `email.enabled` (Rooftop, default true) to the catalog.
- Endpoints:
  - `GET /ops/tenants/{id}/entitlements`;
  - `POST /ops/tenants/{id}/entitlements` with body `{rooftopId?, key, value, effectiveFrom, effectiveTo?, contractRef, reason}`;
  - `POST /ops/tenants/{id}/entitlements/{entId}/end` with body `{endAt, reason}`.

- [ ] **Step 1: Write the failing tests**
  - `Resolution_uses_period_containing_now`.
  - `Overlapping_periods_rejected`.
  - `Rooftop_entitlement_overrides_tenant`.
  - `Sms_enabled_requires_entitlement_and_dealer_switch`.
  - `Dealer_cannot_read_or_write_entitlements_via_api`. There is no dealer endpoint; a dp_app write is denied by the manifest.
  - `End_sets_effective_to_and_audits`.
- [ ] **Step 2:** Run the filter. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filter, then the full Platform suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(settings): contract entitlements with effective dates`.

### Task 5: Provider connections and encrypted secrets

**Files:**
- Create:
  - `src/DealerPlatform.Data/Integration/ProviderConnection.cs`, `ProviderConnectionSecret.cs`, `ProviderSender.cs`;
  - `src/DealerPlatform.Crm/Messaging/Providers/ConnectionSecretReader.cs`;
  - `src/DealerPlatform.Api/Endpoints/Ops/OpsConnectionEndpoints.cs`;
  - `Sql/Repeatable/820_usp_provider_connection_secret.sql`.
- Modify: `src/DealerPlatform.Security/Encryption/Purposes.cs`
- Migration: `IntegrationProviderConnections`. Tables per §7.3. Manifest:
  - `ProviderConnection`: ReadWrite;
  - `ProviderSender`: ReadWrite;
  - `ProviderConnectionSecret`: ProcOnly;
  - `ProcAccess` for `integration.usp_GetProviderConnectionSecret` and `usp_PutProviderConnectionSecret` (dp_app).
- Test: `tests/DealerPlatform.Crm.Tests/Messaging/Providers/ConnectionSecretTests.cs`

**Interfaces:**
- Produces:
  - `enum ProviderKind { Logging, Twilio, SendGrid }`.
  - `enum ProviderChannel { Sms, Email }`.
  - `enum ConnectionOwnership { Platform, Dealer }`.
  - `enum ProviderConnectionStatus { Draft, Active, Disabled, AuthFailed }`.
  - `Purposes.ProviderConnectionCredentials = "integration.ProviderConnectionSecret.Credentials"`, added to `All`.
  - `sealed record ProviderCredentials(string? TwilioAuthToken, string? TwilioApiKeySid, string? TwilioApiKeySecret, string? SendGridApiKey)`. Its `ToString` prints nothing secret (use `PrintMembers`).
  - `ConnectionSecretReader.GetAsync(Guid tenantId, Guid connectionId, int secretVersion, CancellationToken ct) → Task<ProviderCredentials>` decrypts through the proc. It caches for ≤ 5 min per (ConnectionId, SecretVersion), and on each cache load writes the audit row `Read:Credentials`.
  - `ConnectionSecretReader.GetVerificationSetAsync(Guid tenantId, Guid connectionId, CancellationToken ct) → Task<IReadOnlyList<ProviderCredentials>>` returns the current secret plus any secret retired less than 24 h ago.
  - `ProviderConnectionService.PutSecretAsync(db, tenantId, connectionId, ProviderCredentials creds, string setBy, CancellationToken ct)`:
    - inserts a new version row;
    - retires the previous one (`RetiredAt = now`);
    - sets `SecretVersion`, `SecretHint` (last 4 of the primary secret), `SecretSetAt` and `SecretSetBy`.
- Endpoints (operator only):
  - `POST /ops/tenants/{id}/connections` with body `{rooftopId?, provider, channel, config}`;
  - `PUT /ops/tenants/{id}/connections/{cid}/secret` with body `{credentials}` → 204;
  - `GET /ops/tenants/{id}/connections` returns hints only;
  - `POST .../{cid}/status` with body `{status, reason}`.
- Impersonation: impersonating operators are refused on PUT secret, and on GET they see no hint.

- [ ] **Step 1: Write the failing tests**
  - `Secret_never_returned_by_any_endpoint`. Fetch every connection endpoint, then search the bodies for the fake token.
  - `Secret_change_audits_hint_and_version_only`.
  - `Dp_app_cannot_select_secret_table`.
  - `Rotation_keeps_previous_for_verification_24h`.
  - `Ciphertext_bound_to_row`. Copying the ciphertext to another row fails decryption.
  - `Cache_reloads_on_version_change`.
  - `Credentials_ToString_has_no_secret`.
- [ ] **Step 2:** Run the filter. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filter, the isolation suite and the full suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(integration): provider connections with envelope-encrypted, write-only secrets`.

### Task 6: Provider resolver and sending gate

**Files:**
- Create: `src/DealerPlatform.Crm/Messaging/Providers/IMessagingProviderResolver.cs`, `ProviderConnectionContext.cs`, `MessagingProviderResolver.cs`
- Modify:
  - `ISmsProvider.cs`, `IEmailProvider.cs` (the `connection` parameter);
  - the Logging providers;
  - `MessagingProviders.cs` (validation);
  - `MessageSender` (resolve at claim);
  - `CampaignSendJobHandler`, `ProcessStepJobHandler`, `AppointmentReminderJobHandler` (skip reasons).
- Test: `tests/DealerPlatform.Crm.Tests/Messaging/Providers/ResolverGateTests.cs`

**Interfaces:**
- Consumes Tasks 4, 5 and 10 (`IChannelLiveStatus.IsLiveAsync`).
- Produces:
  - `sealed record ProviderConnectionContext(Guid TenantId, Guid ConnectionId, ProviderKind Provider, int SecretVersion, JsonElement Config)` with `static ProviderConnectionContext None`.
  - `ISmsProvider.SendAsync(ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct)`, and the same for email.
  - `abstract record ProviderResolution`, with:
    - `Ready(ISmsProvider? Sms, IEmailProvider? Email, ProviderConnectionContext Connection, string FromAddress)`;
    - `Blocked(string Reason)`, where Reason is one of `channel-not-entitled`, `channel-disabled`, `channel-not-live` or `no-connection`.
  - `IMessagingProviderResolver.ResolveAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, ContactChannel channel, CancellationToken ct) → Task<ProviderResolution>`.
  - Connection lookup order: the rooftop connection, then the tenant connection, Active only.
  - Config `Crm:Messaging:ForceLogging` (bool, default false outside Development) forces the Logging providers everywhere, as a kill switch.
  - `MessagingProviders.Validate` no longer refuses Twilio or SendGrid. It now validates the platform settings those providers need, but only when some connection uses them; the check is lazy, at first resolve.
- At claim, `Blocked` fails the message with its reason as a timeline note. Campaigns record `Skipped(<reason>)`.

- [ ] **Step 1: Write the failing tests**
  - `Not_entitled_blocks_send`.
  - `Dealer_switch_off_blocks_send`.
  - `Not_live_blocks_send`.
  - `Rooftop_connection_overrides_tenant`.
  - `Force_logging_routes_to_stub`.
  - `Gate_closes_mid_campaign` (Review Focus 4). End the entitlement between two batches; the second batch skips every recipient with `channel-not-entitled`.
- [ ] **Step 2:** Run the filter. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filter, then the full Crm suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(crm): per-connection provider resolution and sending gate`.

### Task 7: Usage metering and allowance

**Files:**
- Create: `src/DealerPlatform.Data/Crm/MessageUsage.cs`, `src/DealerPlatform.Crm/Messaging/Usage/UsageMeter.cs`, `AllowanceGate.cs`, `src/DealerPlatform.Crm/Messaging/Sending/SmsSegments.cs`
- Modify: `MessageSender` (gate at claim, meter at outcome), `CampaignSendJobHandler`
- Migration: `CrmMessageUsage` (unique on `(TenantId, RooftopId, Channel, PeriodStart)`, manifest ReadWrite)
- Test: `tests/DealerPlatform.Crm.Tests/Messaging/Usage/AllowanceTests.cs`

**Interfaces:**
- Produces:
  - `SmsSegments.Count(string body) → int`. GSM-7 single message is 160 characters, concatenated segments 153. UCS-2 (any character outside GSM-7, including the extension table) single is 70, concatenated 67. Extension characters count as 2 in GSM-7.
  - `UsageMeter.AddAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, ProviderChannel channel, int units, DateTime nowUtc, CancellationToken ct) → Task<UsageCrossing>`. It uses an atomic `UPDATE … OUTPUT` or `MERGE` with UPDLOCK. `UsageCrossing` is `None`, `Crossed80` or `Crossed100`, computed from before and after against the allowance.
  - `AllowanceGate.CheckAsync(db, tenantId, rooftopId, channel, MessagePurpose? purpose, bool isSystem, DateTime nowUtc, ct) → Task<string?>` returns a blocking reason or null:
    - `allowance-exceeded` when usage ≥ allowance and purpose is Automated or Marketing;
    - also for Transactional or Conversational when the entitlement `allowance.blockEssential` is true;
    - **never** when `isSystem`.
  - Units: SMS segments come from `ProviderSendResult.Segments` when the provider returns them, otherwise `SmsSegments.Count`. Email is 1. `ProviderSendResult` gains `int? Segments`.
  - The period starts on the first of the month, 00:00, in the rooftop's zone.
  - Crossing alerts: one realtime event `crm.usage.threshold {rooftopId, channel, threshold}` plus one ops note per threshold per period.
- An allowance of 0 with `included = true` means unlimited. Document this in the catalog.

- [ ] **Step 1: Write the failing tests**
  - `Segments_gsm_ucs2_and_extension` (theory):
    - 160 GSM chars → 1;
    - 161 → 2;
    - 70 with an emoji → 1;
    - 71 with an emoji → 2;
    - 159 GSM chars plus `€` → 2.
  - `Automated_blocked_at_allowance_transactional_not`.
  - `Block_essential_entitlement_blocks_transactional_not_system`.
  - `Alerts_at_80_and_100_once_per_period`.
  - `Concurrent_sends_at_boundary_alert_once` (Review Focus 5). Run two parallel claims around the boundary: exactly one `Crossed100`, with overshoot ≤ one message's units.
  - `Zero_allowance_means_unlimited`.
- [ ] **Step 2:** Run the filter. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filter, then the full Crm suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(crm): message usage metering and allowance gate`.

### Task 8: Dealer-captured consent rule and the narrow third-party override

**Files:**
- Create: `src/DealerPlatform.Data/Crm/ConsentEvidence.cs`, `src/DealerPlatform.Crm/Messaging/ThirdPartyConsentKillSwitchJobHandler.cs`
- Modify:
  - `ContactConsent.cs` (`CapturedBy`);
  - every consent writer: `LeadProcessor`, `CustomerService.RecordConsentAsync`, `InboundMessageService` (START), `RevocationService`, `MessageSender` (provider-optout);
  - `ConsentPolicy.cs`.
- Migration: `CrmConsentCapturedBy`, including:
  - the column, with existing rows backfilled from `Source`: lead-intake sources become `ThirdPartyLead`, everything else `Dealer`;
  - the `ConsentEvidence` table;
  - `crm.ThirdPartyConsentSource` (the allowlist).
- Test: `tests/DealerPlatform.Crm.Tests/Messaging/ThirdPartyConsentTests.cs`

**Interfaces:**
- Produces:
  - `enum ConsentCapturedBy { Dealer, ThirdPartyLead }`, stored on `ContactConsent.CapturedBy`.
  - `ConsentEvidence : TenantEntity` with `Guid ConsentId`, `string DisclosureText` (max 2000), `DateTime CapturedAt`, `string? IpAddress` (45), `string? CertificateRef` (200) and `Guid LeadSourceId`. At least one of `IpAddress` and `CertificateRef` is required (CHECK).
  - `ThirdPartyConsentSource : TenantEntity` with `Guid LeadSourceId`, `DateTime ApprovedAt`, `string ApprovedBy` and `string Reason`. Operator endpoints: `GET/POST/DELETE /ops/tenants/{id}/third-party-consent-sources`.
  - `ConsentPolicy` rule: an OptIn that is `ThirdPartyLead` qualifies for Automated or Marketing SMS **only if** all of the following hold:
    - the entitlement `sms.allowThirdPartyLeadConsent` is effective for the rooftop;
    - the consent's lead source is on the allowlist;
    - a `ConsentEvidence` row exists for the consent, with IP or certificate;
    - the disclosure text contains the rooftop's or group's legal name (case-insensitive).

    Otherwise the result is `Denied("sms-consent-third-party")`.
  - The kill switch job `crm.consent.third_party_check` runs daily per tenant that has the entitlement. Over a trailing 30 days of third-party-consent sends, it computes:
    - opt-out rate = opt-outs ÷ sends;
    - complaint rate = provider spam/blocked codes ÷ sends.

    Above `ThirdPartyConsentOptions.MaxOptOutRate` (default 0.02) or `MaxComplaintRate` (default 0.003), it calls `EntitlementService.EndAsync` with reason `auto-kill-switch`, pauses those enrollments and alerts operators.
- ADF lead intake writes ConsentEvidence when the lead payload carries disclosure, IP or certificate fields. Map the ADF `<comments>` and provider extension fields if present; otherwise write nothing, so the consent stays ineligible.

- [ ] **Step 1: Write the failing tests**
  - `Backfill_marks_lead_intake_consent_third_party`.
  - `Third_party_consent_denied_for_automated_by_default`.
  - `Allowed_only_with_entitlement_allowlist_evidence_and_named_dealer`. A theory removes each condition in turn, and each removal gives Denied.
  - `Conversational_unaffected_by_third_party_rule`.
  - `Kill_switch_ends_entitlement_above_threshold`.
  - `Evidence_requires_ip_or_certificate`.
- [ ] **Step 2:** Run the filter. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filter, then the full Crm suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(crm): dealer-captured consent for automated SMS, narrow third-party override`.

### Task 9: Twilio SMS provider and callbacks

**Files:**
- Create:
  - `src/DealerPlatform.Crm/Messaging/Twilio/TwilioClient.cs`, `TwilioSmsProvider.cs`, `TwilioSignature.cs`, `TwilioCallbackTranslator.cs`;
  - `src/DealerPlatform.Data/Integration/ProviderWebhookRoute.cs`;
  - `Sql/Repeatable/821_usp_resolve_provider_webhook.sql`;
  - `src/DealerPlatform.Api/Endpoints/Crm/ProviderWebhookEndpoints.cs`;
  - `tests/DealerPlatform.Testing.Api/FakeProviders/FakeTwilio.cs`.
- Modify: `SystemSmsHandler` (`providerHandlesStopReply`), `InboundMessageService` (accept the common inbound event)
- Migration: `IntegrationProviderWebhookRoutes` (outside RLS, ProcOnly, like `InboundRoute`)
- Test: `tests/DealerPlatform.Crm.Tests/Messaging/Twilio/TwilioProviderTests.cs`, `TwilioCallbackTests.cs`

**Interfaces:**
- Produces:
  - `TwilioSmsProvider : ISmsProvider`.
    - Send: `POST /2010-04-01/Accounts/{SubaccountSid}/Messages.json` with `MessagingServiceSid` (from config), `To`, `Body`, `StatusCallback` = `{Webhooks:PublicBaseUrl}/webhooks/twilio/{routeKey}/status?m={messageId:N}`, and `ValidityPeriod` (seconds; computed by `MessageSender` and passed in `OutboundSms.ValidityPeriodSeconds`, a new `int?`).
    - Auth: API key SID/secret if present, otherwise SubaccountSid with the auth token.
    - Returns `ProviderSendResult(sid, Segments: num_segments)`.
  - Error mapping (`ProviderSendException`):
    - HTTP 429 or 5xx, or a timeout → `Transient`;
    - 21610 → `OptedOut`;
    - 21211, 21614, 21612 → `Permanent`;
    - other 4xx → `Permanent`.
  - Lookup: `GET Messages.json?To=&From=&DateSent>=` over the window, matched by SHA-256 of the body against `BodyHash`. One match → `Found`; none → `NotFound`; several → `Unknown`.
  - `TwilioSignature.IsValid(string authToken, string fullUrl, IReadOnlyDictionary<string,string> form, string headerSignature) → bool` computes Base64(HMAC-SHA1(token, url + concat(sorted key+value))) and compares in constant time.
  - Route keys: `ProviderWebhookRouteService.CreateAsync(tenantId, connectionId, provider) → string routeKey` (128-bit random, base64url; the SHA-256 is stored), and `usp_ResolveProviderWebhook(@KeyHash) → (TenantId, ConnectionId)`.
  - Endpoints:
    - `POST /webhooks/twilio/{routeKey}/status`: maps the Twilio `MessageStatus` to `DeliveryStatus` (`queued`/`sending`/`sent` → Sent; `delivered` → Delivered; `undelivered`/`failed` → Failed with `ErrorCode`). It matches by `m`, or by `MessageSid`.
    - `POST /webhooks/twilio/{routeKey}/sms`: inbound. It resolves the rooftop by the `To` number through `InboundAddress` (unchanged R5 routing), then calls `InboundMessageService`. The reply is empty TwiML (`<Response/>`).
    - Unknown key or bad signature → 404, counted toward the failure-only IP bucket.
    - The URL used for verification is `{Webhooks:PublicBaseUrl}` + path + query, never forwarded headers.
  - Callback dedupe uses `ProviderEventReceipt(ProviderKind, EventId)`, a unique table: the Twilio key is `MessageSid + MessageStatus`, and the inbound key is `MessageSid`.
  - Early callbacks: a status callback for a message still `Sending`, with no provider id yet, is stored on the message's `PendingProviderStatus` column. `RecordOutcomeAsync` applies it.
  - `SystemSmsHandler` skips the CRM STOP confirmation when the connection's config has `providerHandlesStopReply = true`; the opt-out is still recorded.

- [ ] **Step 1: Write the failing tests**
  - Signature: `Twilio_signature_valid_and_tampered`. Use Twilio's documented example vector.
  - Send request: `Send_sets_validity_period_and_status_callback`.
  - Send error mapping: `Error_21610_maps_to_opted_out`.
  - Lookup: `Lookup_matches_body_hash_single_found_multiple_unknown`.
  - Inbound routing: `Inbound_stop_routes_to_rooftop_and_opts_out`.
  - Opt-out reply suppression: `Provider_handles_stop_reply_suppresses_confirmation`.
  - `Status_callback_before_outcome_is_applied` (Review Focus 1).
  - `Duplicate_status_callback_is_idempotent` (Review Focus 2).
  - `Callback_signed_with_rotated_token_accepted_within_24h` (Review Focus 3).
  - `Unknown_route_key_404`.
- [ ] **Step 2:** Run the filters. Expected: FAIL.
- [ ] **Step 3:** Implement. `FakeTwilio` is an `HttpMessageHandler` returning recorded JSON. No live calls.
- [ ] **Step 4:** Run the filters, then the full suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(crm): Twilio SMS provider, signed callbacks and route keys`.

### Task 10: Onboarding model and state machine

**Files:**
- Create: `src/DealerPlatform.Data/Integration/MessagingOnboarding.cs`, `src/DealerPlatform.Crm/Onboarding/OnboardingService.cs`, `OnboardingSteps.cs`, `src/DealerPlatform.Api/Endpoints/Ops/OpsOnboardingEndpoints.cs`
- Create also: `IChannelLiveStatus` (interface and implementation; Task 6 consumes it)
- Migration: `IntegrationMessagingOnboarding`
- Test: `tests/DealerPlatform.Crm.Tests/Onboarding/OnboardingStateTests.cs`

**Interfaces:**
- Produces:
  - `enum OnboardingTrack { SmsBrand, SmsRooftop, EmailGroup, EmailRooftopDomain }`.
  - `enum OnboardingStepStatus { NotStarted, InProgress, WaitingOnProvider, ActionRequired, Done, Failed }`.
  - `MessagingOnboarding : TenantEntity` with:
    - `OnboardingTrack Track`;
    - `Guid? RooftopId` (for `SmsBrand`, the rooftop when it is a separate EIN brand unit, null for the group);
    - `string Step`, `OnboardingStepStatus Status`;
    - `string? ProviderRef` (200), `string? LastError` (500, no PII);
    - `DateTime UpdatedAt`, `string UpdatedBy`;
    - unique `(TenantId, Track, RooftopId, Step)`.
  - `OnboardingSteps`: ordered step names per track, as exact strings:
    - `SmsBrand`: `business-profile`, `brand`, `campaign`, `messaging-service`, `carrier-optout`;
    - `SmsRooftop`: `number`, `test-send`, `live`;
    - `EmailGroup`: `subuser`, `subdomain`, `test-send`, `live`;
    - `EmailRooftopDomain`: `domain-requested`, `domain-verified`, `live`.
  - `OnboardingService.SetAsync(db, tenantId, track, rooftopId, step, status, providerRef, lastError, updatedBy, ct)`. It refuses to set a step `Done` while an earlier step in its track isn't `Done` (409 `onboarding-out-of-order`).
  - `IChannelLiveStatus.IsLiveAsync(tenantId, rooftopId, channel, ct)`:
    - SMS is live when the rooftop's `SmsRooftop.live` is Done **and** its brand unit's `carrier-optout` is Done. The brand unit is the rooftop's own `SmsBrand` rows if it has a separate EIN, otherwise the group's.
    - Email is live when `EmailGroup.live` is Done, or the rooftop's `EmailRooftopDomain.live` is Done.
  - `GET /ops/tenants/{id}/onboarding` returns all tracks with their steps.
  - `POST /ops/tenants/{id}/onboarding/{track}/{step}` with body `{rooftopId?, status, providerRef?, note?}` is for manual steps such as `carrier-optout`. Provider-driven steps are set by Tasks 12–13.
  - `business-profile` PII (EIN, contact name, email, phone) is stored encrypted with a new purpose `integration.MessagingOnboarding.BusinessProfile`, in a 1:1 `MessagingBusinessProfile` table whose AAD row id is the brand unit's onboarding row id.

- [ ] **Step 1: Write the failing tests**
  - `Steps_must_complete_in_order`.
  - `Sms_live_requires_rooftop_live_and_brand_carrier_optout`.
  - `Separate_ein_rooftop_uses_own_brand_unit`.
  - `Email_live_via_group_or_own_domain`.
  - `Business_profile_pii_encrypted_and_not_logged`.
- [ ] **Step 2:** Run the filter. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filter, then the full suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(crm): messaging onboarding state machine`.

### Task 11: SendGrid email provider and event webhook

**Files:**
- Create: `src/DealerPlatform.Crm/Messaging/SendGrid/SendGridClient.cs`, `SendGridEmailProvider.cs`, `SendGridSignature.cs`, `SendGridEventTranslator.cs`, `tests/DealerPlatform.Testing.Api/FakeProviders/FakeSendGrid.cs`
- Modify: `ProviderWebhookEndpoints.cs`, `CustomerService.RecordConsentAsync` (suppression sync hook)
- Test: `tests/DealerPlatform.Crm.Tests/Messaging/SendGrid/SendGridProviderTests.cs`, `SendGridEventTests.cs`

**Interfaces:**
- Produces:
  - `SendGridEmailProvider : IEmailProvider`.
    - Send: `POST /v3/mail/send` with the subuser API key, `from` (the rooftop's From address and display name), `reply_to` (the rooftop's crm inbound address), `subject`, HTML content, `headers` (`List-Unsubscribe`, `List-Unsubscribe-Post`) and `custom_args {dp_message_id}`.
    - Success is 202. The provider id is the `X-Message-Id` header.
    - Errors: 429 or 5xx or a timeout → `Transient`; 4xx → `Permanent`.
    - Lookup always returns `Unknown` (spec call 2).
  - `SendGridSignature.IsValid(string publicKeyBase64, string timestamp, byte[] rawBody, string signatureBase64, DateTimeOffset now) → bool`. It verifies ECDSA P-256 / SHA-256 over `timestamp + rawBody` and rejects when |now − timestamp| > 5 min.
  - `POST /webhooks/sendgrid/{routeKey}/events`: verify, then translate each event using the §7.4 table. The message is matched by `dp_message_id`. Dedupe is by `sg_event_id` through `ProviderEventReceipt`.
  - `ISuppressionSync.OnOptInAsync(tenantId, emailAddress, ct)` is called when a Written email OptIn is recorded. It deletes the address from the subuser's global unsubscribes and bounces (`DELETE /v3/asm/suppressions/global/{email}` and `DELETE /v3/suppression/bounces/{email}`, the address URL-escaped, sent `on-behalf-of` the subuser; corrected in Task 11 fix round 1: `/v3/suppression/unsubscribes` is not a delete route). It **never** touches `spam_reports`. The call runs after commit through the outbox (`crm.email.suppression_sync`), so a SendGrid failure doesn't roll back the consent.

- [ ] **Step 1: Write the failing tests**
  - `Send_includes_headers_custom_args_reply_to`.
  - `Signature_valid_tampered_and_replayed`, with a timestamp 6 minutes old.
  - `Event_mapping_table` (theory over every row of §7.4).
  - `Dropped_marks_failed_with_reason`.
  - `Spamreport_opts_out_and_pauses_marketing`.
  - `Duplicate_sendgrid_event_is_idempotent`.
  - `OptIn_clears_unsubscribe_and_bounce_never_spam`.
- [ ] **Step 2:** Run the filters. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filters, then the full suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(crm): SendGrid email provider and signed event webhook`.

### Task 12: Twilio provisioning (subaccount, Trust Hub, messaging service, numbers)

**Files:**
- Create: `src/DealerPlatform.Crm/Messaging/Twilio/TwilioProvisioning.cs`, `src/DealerPlatform.Crm/Onboarding/OnboardingReconcilerJobHandler.cs`
- Modify: `OpsOnboardingEndpoints.cs`, `FakeTwilio.cs`
- Test: `tests/DealerPlatform.Crm.Tests/Onboarding/TwilioProvisioningTests.cs`

**Interfaces:**
- Consumes Tasks 5, 9 and 10.
- Uses the platform parent credentials, read from `Twilio:Parent:AccountSid` and `Twilio:Parent:AuthToken` (Key Vault or env; validated lazily).
- Produces the operator actions, each `POST /ops/tenants/{id}/onboarding/sms/...`:
  - `subaccount` creates or reuses the group's subaccount (or a separate one per entitlement `sms.separateSubaccount` for an EIN rooftop). It creates the `ProviderConnection` (Twilio, Sms) and stores the subaccount auth token as its secret via `PutSecretAsync`.
  - `business-profile` with body `{rooftopId?, legalName, ein, address, contact}` creates the Trust Hub secondary customer profile, using the profile and end-user endpoints and the evaluation submission.
  - `brand` registers the brand.
  - `campaign` with body `{rooftopId?, useCase, sampleMessages[], optInDescription}`. `optInDescription` is pre-filled by `CampaignRegistrationText.Build(tenant, rooftop?)` from the dealer's own consent capture only (U-P4-7); when the brand unit's `sms.allowThirdPartyLeadConsent` is effective, it appends the allowlisted lead-source flow. One campaign per brand unit, or per rooftop when `sms.campaignPerRooftop` is set.
  - `messaging-service` creates the service with inbound and status URLs set to the route-keyed webhook URLs, and attaches the campaign.
  - `number` with body `{rooftopId, areaCode?}`:
    - buys a 10DLC number;
    - adds it to the messaging service;
    - in one transaction, creates the `ProviderSender` and the rooftop's crm `InboundAddress` (kind Sms) through `usp_InboundAddress`;
    - refuses past `sms.numbersPerRooftop`.
  - `test-send` with body `{rooftopId, to}` sends a fixed Transactional test text through the normal path.
- `OnboardingReconcilerJobHandler` (job `crm.onboarding.reconcile`, every 15 min per tenant with steps `WaitingOnProvider`) polls the profile, brand and campaign status and moves steps to `Done` or `ActionRequired` with the provider's reason code.

- [ ] **Step 1: Write the failing tests** (all against FakeTwilio)
  - `Subaccount_creates_connection_and_stores_token_encrypted`.
  - `Campaign_text_excludes_third_party_flow_by_default`.
  - `Number_purchase_creates_sender_and_inbound_address_atomically`.
  - `Numbers_per_rooftop_entitlement_enforced`.
  - `Reconciler_moves_brand_to_done_or_action_required`.
  - `Separate_subaccount_entitlement_creates_rooftop_subaccount`.
- [ ] **Step 2:** Run the filter. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filter, then the full suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(crm): Twilio onboarding provisioning and reconciler`.

### Task 13: SendGrid provisioning and per-dealer subdomains

**Files:**
- Create: `src/DealerPlatform.Crm/Messaging/SendGrid/SendGridProvisioning.cs`, `src/DealerPlatform.Crm/Onboarding/IDnsZoneClient.cs`, `AzureDnsZoneClient.cs`, `tests/DealerPlatform.Testing.Api/FakeProviders/FakeDnsZone.cs`
- Modify: `OpsOnboardingEndpoints.cs`, `OnboardingReconcilerJobHandler.cs`
- Test: `tests/DealerPlatform.Crm.Tests/Onboarding/SendGridProvisioningTests.cs`

**Interfaces:**
- Uses the platform settings `SendGrid:Parent:ApiKey`, `SendGrid:Ips` (string array) and `Email:SharedParentDomain`, plus Azure DNS settings (`AzureDns:SubscriptionId`, `ResourceGroup`, `ZoneName`; managed identity auth). All of these come from config or Key Vault and are never committed.
- Produces:
  - `IDnsZoneClient.UpsertCnameAsync(string relativeName, string target, CancellationToken ct)` and `DeleteRecordAsync(string relativeName, CancellationToken ct)`.
  - Operator actions, each `POST /ops/tenants/{id}/onboarding/email/...`:
    - `subuser` creates the subuser with the IPs, creates the `ProviderConnection` (SendGrid, Email) and stores a subuser-scoped API key (Mail Send plus Suppressions) as its secret.
    - `subdomain`:
      - creates `{tenantSlug}.{SharedParentDomain}` domain authentication for the subuser;
      - writes the returned CNAMEs through `IDnsZoneClient`;
      - validates;
      - configures the subuser's signed event webhook to `/webhooks/sendgrid/{routeKey}/events` and stores its public key in `ConfigJson` (it is not a secret).
    - `test-send` with body `{rooftopId, to}` sends a Transactional test email.
    - `own-domain` with body `{rooftopId?, domain}` requests domain authentication and returns the CNAMEs for the dealer. `own-domain/verify` validates; on success the From address moves to the dealer domain.
  - The rooftop From address is `{rooftopSlug}@{tenantSlug}.{SharedParentDomain}` until an own domain is Live.
  - `tenantSlug` and `rooftopSlug` are lowercase `[a-z0-9-]{1,40}`, derived from the names and stored on the onboarding rows for stability.

- [ ] **Step 1: Write the failing tests**
  - `Subuser_creates_connection_with_scoped_key`.
  - `Subdomain_writes_cnames_and_configures_signed_webhook`.
  - `From_address_uses_tenant_subdomain_until_own_domain_live`.
  - `Own_domain_verify_switches_from_address`.
  - `Slug_is_stable_and_safe`.
- [ ] **Step 2:** Run the filter. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filter, then the full suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(crm): SendGrid onboarding with per-dealer authenticated subdomains`.

### Task 14: Campaign pacing by brand throughput

**Files:**
- Modify: `CampaignSendJobHandler.cs`, `CampaignSendOptions.cs`
- Test: `tests/DealerPlatform.Crm.Tests/Campaigns/CampaignPacingTests.cs`

**Interfaces:**
- Consumes the `SmsBrand` onboarding row and `ProviderRef`, plus the setting `sms.campaignRatePerMinute`.
- Produces:
  - The SMS campaign batch size per run is `min(BatchSize, brandThroughputPerMinute)`.
  - `brandThroughputPerMinute` comes from the `SmsBrand.campaign` step's stored throughput: `ConfigJson.throughputPerMinute`, set by the reconciler from Twilio's campaign data or by the operator. The default is 60.
  - A Dealer setting `sms.campaignRatePerMinute` lower than that throughput lowers the batch further; a higher value is clamped.
  - The next run is scheduled at +60 s for SMS campaigns. Email campaigns keep the Plan 3 1 s cadence and time budget.

- [ ] **Step 1: Write the failing tests**
  - `Sms_batch_limited_to_brand_throughput`.
  - `Dealer_rate_only_lowers`.
  - `Email_campaign_cadence_unchanged`.
- [ ] **Step 2:** Run the filter. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filter, then CampaignTests. Expected: PASS.
- [ ] **Step 5:** Commit `feat(crm): pace SMS campaigns to brand throughput`.

### Task 15: Wiring, isolation, end-to-end tests, ops doc

**Files:**
- Modify:
  - `CrmServiceCollectionExtensions.cs` (all new services, job kinds, typed HttpClients);
  - `Program.cs`, `WorkersHost.cs`;
  - Api and Workers `StartupValidation` (`Webhooks:PublicBaseUrl` must be https and non-loopback outside Development and Test; platform provider settings validated lazily);
  - the RLS isolation suite (all new tables; `ProviderConnectionSecret` and `ProviderWebhookRoute` are ProcOnly and dp_app SELECT is denied);
  - `docs/operations/crm-intake.md` (new sections).
- Create:
  - `tests/DealerPlatform.Crm.Tests/EndToEnd/ProviderFlowTests.cs`;
  - `tests/DealerPlatform.Crm.Tests/Live/ProviderSmokeTests.cs`, skipped unless the env vars `DP_LIVE_TWILIO_*` and `DP_LIVE_SENDGRID_*` are set.

**Interfaces:**
- Consumes everything above.

- [ ] **Step 1: Write the failing tests**
  - `Isolation_suite_covers_plan4_tables`.
  - `Onboard_then_send_sms_end_to_end`, using FakeTwilio through the real Workers host and SchedulerHost: onboarding steps, then a cadence SMS, then a status callback, then `Delivered`. Another tenant sees nothing.
  - `Inbound_stop_via_twilio_blocks_next_auto_sms_end_to_end`.
  - `Campaign_email_via_sendgrid_with_unsubscribe_end_to_end`: send, then a SendGrid `unsubscribe` event, then the email OptOut.
  - `Workers_host_starts_with_new_jobs_and_stops_cleanly`.
- [ ] **Step 2:** Run `dotnet test DealerPlatform.sln`. Expected: the new tests FAIL.
- [ ] **Step 3:** Implement the wiring, and update the ops doc with:
  - the platform settings table (env-var forms, all required-when-used);
  - the onboarding runbook per track;
  - Twilio Support's opt-out disablement request;
  - the SendGrid plan, IPs and subuser notes;
  - the DNS zone delegation for the shared parent domain;
  - the allowance and entitlement keys;
  - the third-party consent override safeguards;
  - the §12 verification checklist;
  - removal of the Plan 3 "before connecting a real provider" warning, replaced by the two-phase description.
- [ ] **Step 4:** Run `dotnet test DealerPlatform.sln`. Expected: all assemblies PASS; paste the totals lines into the report.
- [ ] **Step 5:** Commit `feat(crm): wire real providers, isolation and end-to-end coverage, ops guide`.
