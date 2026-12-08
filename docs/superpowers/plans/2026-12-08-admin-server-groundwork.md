# Admin Console Server Groundwork (Plan 5) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Everything the admin console screens need from the server: one-command local start with Aspire, account status that switches a dealer off everywhere, bring-your-own provider accounts, staff changing dealer settings while viewing as the dealer, and the API the screens call.

**Architecture:**
- **Account status is enforced at three doors**, each reading `platform.Tenant.Status` as the tenant: the sending gate (new first check), lead intake (hold or refuse) and inbound message handling (keep quietly or drop). Opt-outs and delivery callbacks are never affected.
- **Bring-your-own accounts reuse the connection model.** A per-channel entitlement says the dealer owns the provider account. The connection row has `Ownership = Dealer`, keys go through the existing encrypted write-only path after a live verification call, and onboarding adopts what already exists in the dealer's account instead of creating it.
- **Impersonation gains a write session.** The read-only header stays as it is. A staff member opens a time-limited session with a reason; only endpoints explicitly marked for it accept writes, with a fixed permission set, and every write is audited against the staff member.
- **New API surface** is additive: `/api/admin/*` for dealer administrators, richer `/ops/tenants`, usage reads, an OpenAPI document.

**Tech Stack:** .NET 10, ASP.NET Core minimal APIs, EF Core 10, SQL Server (RLS, security manifest), RabbitMQ, Redis, xUnit with Testcontainers, .NET Aspire 13.x (`Aspire.Hosting.AppHost`, `Aspire.Hosting.SqlServer`, `Aspire.Hosting.RabbitMQ`, `Aspire.Hosting.Redis`), `Microsoft.AspNetCore.OpenApi`.

**Spec:** `docs/superpowers/specs/2026-12-08-admin-console-design.md`. Read it in full. Section numbers below (§) refer to it. Plan 4's spec (`docs/superpowers/specs/2026-12-06-messaging-providers-design.md`) still binds everything it covers.

**Scope:** server only. The React app, the wizard screens and the dealer administration screens are Plans 6 and 7. Aspire's Vite wiring is added in Plan 6, when the app exists.

**One deliberate difference from the spec (§7.7):** the staff dealer list does not carry a usage percentage. Usage is read per dealer (`GET /ops/tenants/{id}/usage`), which keeps the cross-tenant list procedure to a handful of non-sensitive columns.

**Execution order:** 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13.

## Global Constraints

**Carried over from Plans 1–4 (unchanged):**
- RLS on `SESSION_CONTEXT('TenantId')`; grants only through the `security.*` manifests and `usp_ApplyGrants`; grants to any role other than `dp_app` are inline and reviewed as a security change (`Sql/README.md`).
- Migrations are roll-forward only. Frozen `Sql/*.sql` is never edited (hash-locked); procedures and triggers live in `Sql/Repeatable` and must tolerate older schemas. Each migration's `Down` removes its manifest rows.
- No PII or secrets in logs. Events carry ids only.
- Every update needs If-Match (412 on mismatch, 428 when missing). A rooftop outside the caller's scope is 404.
- The repo is PUBLIC: no secrets, vault names, real domains or tenant ids in committed files. Test credentials are obviously fake: never realistic `AC…`, `SK…` or `SG.` strings.
- Provider secrets are never returned by any API, never audited by value, never logged. Only the hint (last 4), the set time and the actor are shown.
- At-most-once sending, consent rules, quiet hours, STOP handling, signed webhooks and per-brand pacing are unchanged in every mode.
- Test containers request 4 CPUs (capped at the host's NCPU).

**New in this plan (exact values):**
- Tenant "active" means `Status` is `Trial` or `Active`. "Inactive" means `Suspended` or `Closed`.
- New sending-gate reason slug: `tenant-inactive`. It is the **first** check. It is **not** applied to system texts (STOP confirmation, HELP reply).
- New raw-lead status: `LeadRawPayloadStatus.Held`.
- Held-lead release job kind: `crm.lead.release_held`; batch size 200; arrival order (`ReceivedAt`, then `Id`).
- New entitlement keys (Bool, default `false`): `sms.dealerOwnedAccount`, `email.dealerOwnedAccount`.
- Impersonation session: default lifetime 30 minutes, renewable, maximum 8 hours from creation; reason required, 1 to 500 characters. Header `X-Impersonation-Session: {sessionId}` (format "D") alongside `X-Impersonate-Tenant`.
- Impersonation write permission set, exactly: `crm.configure`, `tenant.admin`.
- Dealer administration API requires `tenant.admin` at **every** rooftop of the tenant.
- Status change reason: required, 1 to 500 characters.
- Aspire is for local development only. Tests keep using Testcontainers and never reference the AppHost.

**Commits** end with:
```
Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>
Claude-Session: https://claude.ai/code/session_01EXwUJSfHAVhcEZtD4x7jAz
```

## Review Focus

1. **A STOP reply arriving for a Suspended or Closed dealer.** Expect the opt-out recorded and the confirmation text sent, in both states. *(Task 5 `Stop_is_recorded_and_confirmed_while_suspended_and_closed`.)*
2. **A dealer suspended while a send is already claimed (`Sending`).** Expect that one message to finish normally (at-most-once is not broken by a rollback), and the next claim to be blocked `tenant-inactive`. *(Task 3 `Claimed_send_completes_next_claim_blocked`.)*
3. **Leads arriving during suspension, then reactivation while more arrive.** Expect every held lead processed exactly once, in arrival order, with no "lead stuck" alarm and no duplicate from the reconciler. *(Task 4 `Held_leads_release_once_in_order`, `Reconciler_ignores_held`.)*
4. **An expired or foreign impersonation session used for a write.** Expect 403, nothing written, and the attempt audited. A session for tenant A used with header tenant B, or by another staff member, is refused the same way. *(Task 6 `Session_must_match_operator_tenant_and_be_live`.)*
5. **Dealer-supplied keys that are wrong, or that belong to a different account than the connection already uses.** Expect the save refused with a reason code, the previous keys still in force, and nothing about the keys in logs or audit. *(Task 7 `Rejected_keys_keep_previous_secret`, `Keys_for_another_account_are_refused`.)*

---

## File Structure

- `src/DealerPlatform.AppHost/` (new project): `Program.cs`, `DevBootstrap.cs` (creates the development SQL logins and runs the Migrator).
- `src/DealerPlatform.ServiceDefaults/` (new project): `Extensions.cs` (OpenTelemetry, health, service discovery).
- `src/DealerPlatform.Data/Platform/Tenant.cs`: `TrialEndsAt`. `src/DealerPlatform.Data/Platform/ImpersonationSession.cs`: new entity. `AuditLog.cs`: `OperatorSubject`, `ImpersonationSessionId`.
- `src/DealerPlatform.Crm/Tenancy/TenantAvailability.cs`: the one place that answers "is this dealer on".
- `src/DealerPlatform.Crm/Intake/HeldLeadReleaseJobHandler.cs`: releases held leads.
- `src/DealerPlatform.Crm/Messaging/Providers/ProviderKeyVerifier.cs`: live verification of supplied keys.
- `src/DealerPlatform.Crm/Messaging/Twilio/TwilioAdoption.cs`, `src/DealerPlatform.Crm/Messaging/SendGrid/SendGridAdoption.cs`: bring-your-own onboarding.
- `src/DealerPlatform.Api/Auth/ImpersonationSessions.cs`, `ImpersonatedWriteMetadata.cs`: sessions and the endpoint marker.
- `src/DealerPlatform.Api/Endpoints/Admin/AdminEndpoints.cs`: `/api/admin/*`.
- `src/DealerPlatform.Api/Endpoints/Ops/OpsImpersonationEndpoints.cs`, `OpsUsageEndpoints.cs`, `OpsAdoptionEndpoints.cs`.
- Tests sit beside the existing ones: `tests/DealerPlatform.Platform.Tests/Api/…` for platform behaviour, `tests/DealerPlatform.Crm.Tests/…` for CRM behaviour.

---

### Task 1: Aspire AppHost and ServiceDefaults

**Files:**
- Create: `src/DealerPlatform.AppHost/DealerPlatform.AppHost.csproj`, `Program.cs`, `DevBootstrap.cs`; `src/DealerPlatform.ServiceDefaults/DealerPlatform.ServiceDefaults.csproj`, `Extensions.cs`
- Modify: `DealerPlatform.sln`; `src/DealerPlatform.Api/Program.cs`, `src/DealerPlatform.Workers/Program.cs` (call `AddServiceDefaults()`); `README.md` (a "Run it locally" section)
- Test: `tests/DealerPlatform.Platform.Tests/Infrastructure/ServiceDefaultsTests.cs`

**Interfaces:**
- Produces: `IHostApplicationBuilder.AddServiceDefaults()` in `DealerPlatform.ServiceDefaults`: OpenTelemetry logs, metrics and traces exported by OTLP **only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set**; service discovery; no change to existing health endpoints or to the JSON console logging.
- AppHost resources, by name: `sql` (SQL Server container, persistent volume), `rabbit`, `redis`, `migrator` (runs to completion), `api`, `workers`. `api` and `workers` wait for `migrator`.

**Requirements:**
- The hosts read connection strings named `App`, `Identity`, `Platform`, `Reporting` (API) and `App`, `Relay`, `Scheduler`, `KillSwitch` (Workers). Each is a different SQL login. `DevBootstrap` creates those logins with the same roles `tests/DealerPlatform.Testing/SqlServerFixture.cs` gives them, using passwords Aspire generates as parameters (never committed), then runs the Migrator with `--seed-dev` and creates one development operator whose password is an Aspire parameter.
- Read how the hosts take RabbitMQ and Redis settings (`appsettings.json`, `WorkersHost`, `PlatformServices`) and pass them as environment variables in the shape the hosts already expect. Do not change how the hosts read configuration.
- The OpenTelemetry trace and log pipeline must not record request bodies, query strings, or the redacted path segments `RequestLoggingMiddleware` hides (webhook route keys, intake and unsubscribe tokens).
- Nothing in `src/DealerPlatform.Api`, `Workers` or any test project references the AppHost.

- [ ] **Step 1: Write the failing tests**
  - `Service_defaults_do_not_export_without_endpoint`: build a host with `AddServiceDefaults()` and no OTLP variable; no OTLP exporter is registered.
  - `Service_defaults_keep_health_endpoints`: `ApiFactory` still answers the existing health routes with the same status codes as before.
  - `Traces_do_not_carry_secret_path_segments`: with an in-memory exporter, a request to a webhook route key path produces a span whose attributes do not contain the key.
- [ ] **Step 2:** Run `dotnet test tests/DealerPlatform.Platform.Tests --filter "FullyQualifiedName~ServiceDefaultsTests"`. Expected: FAIL (type missing).
- [ ] **Step 3:** Implement both projects and the host calls.
- [ ] **Step 4:** Run the filter, then `dotnet build DealerPlatform.sln`. Expected: PASS, 0 warnings. Then start `dotnet run --project src/DealerPlatform.AppHost` and confirm in its console that `migrator` finished and `api` and `workers` are Running; record the result in the report. If Docker cannot start the AppHost in the build environment, say so in the report instead of claiming it ran.
- [ ] **Step 5:** Commit `feat: Aspire AppHost and service defaults for local development`.

### Task 2: Account status data, reason and availability

**Files:**
- Modify: `src/DealerPlatform.Data/Platform/Tenant.cs`; `src/DealerPlatform.Data/Sql/Repeatable/111_usp_set_tenant_status.sql`; `src/DealerPlatform.Api/Endpoints/OpsEndpoints.cs` (`StatusRequest`, `SetStatusAsync`); `src/DealerPlatform.Caching/TenantSettingsCache.cs` only if the snapshot needs `TrialEndsAt` (it does not: do not add it)
- Create: `src/DealerPlatform.Crm/Tenancy/TenantAvailability.cs`
- Migration: `PlatformTenantTrialEndsAt` (`platform.Tenant.TrialEndsAt datetime2(3) NULL`)
- Test: `tests/DealerPlatform.Platform.Tests/Api/TenantStatusTests.cs`, `tests/DealerPlatform.Crm.Tests/Tenancy/TenantAvailabilityTests.cs`

**Interfaces:**
- Produces:
  - `Tenant.TrialEndsAt` (`DateTime?`, UTC).
  - `platform.usp_SetTenantStatus @Status, @Reason NVARCHAR(500), @TrialEndsAt DATETIME2(3) = NULL`. `@Reason` blank or NULL → `THROW 50075`. `@TrialEndsAt` is stored when `@Status = 'Trial'` and cleared for every other status. A `Closed` tenant cannot change status: `THROW 50076`. The audit row's `AfterJson` gains `Reason` and `TrialEndsAt`. The repeatable must still run where `TrialEndsAt` does not exist yet (it is EXEC'd by migration `OperatorProcs`): build the column write with dynamic SQL guarded by `COL_LENGTH`, as `Sql/README.md` requires.
  - `POST /ops/tenants/{id}/status` body `{status, reason, trialEndsAt?}`. Missing reason → 400 `errors.reason`. 50076 → 409 `tenant-closed`. `trialEndsAt` in the past or with a non-Trial status → 400.
  - `TenantAvailability` (static, in `DealerPlatform.Crm.Tenancy`):
    - `Task<TenantStatus> StatusAsync(PlatformDbContext db, CancellationToken ct)`: reads `platform.Tenant` for the context's tenant, uncached, inside the caller's transaction if there is one.
    - `static bool IsActive(TenantStatus s)` → `s is Trial or Active`.
  - `ITenantAvailability { Task<bool> IsOnlineAsync(Guid tenantId, CancellationToken ct); }` with `TenantAvailabilityService(ITenantSettingsCache cache)` (cached, for website serving later). Registered in `AddCrm`.

- [ ] **Step 1: Write the failing tests**
  - `Status_change_needs_a_reason` → 400.
  - `Status_change_audits_reason_and_operator`: the `Ops:SetTenantStatus` row has the reason and the operator subject.
  - `Trial_end_date_is_stored_and_cleared_on_other_status`.
  - `Closed_cannot_be_reopened` → 409 `tenant-closed`.
  - `Availability_reads_uncached_status`: change status by procedure, `StatusAsync` on a fresh context returns the new value at once.
  - `Is_online_false_for_suspended_and_closed`.
- [ ] **Step 2:** Run both filters. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filters, then the Data and Platform suites (the repeatable and script-rule tests must pass). Expected: PASS.
- [ ] **Step 5:** Commit `feat(platform): status reason, trial end date and tenant availability`.

### Task 3: Sending gate blocks inactive dealers

**Files:**
- Modify: `src/DealerPlatform.Crm/Messaging/Providers/MessagingProviderResolver.cs`, `ProviderResolution.cs` (`SendGateReasons.TenantInactive = "tenant-inactive"`), `IMessagingProviderResolver.cs` (doc only)
- Test: `tests/DealerPlatform.Crm.Tests/Messaging/Providers/ResolverGateTests.cs` (add), `tests/DealerPlatform.Crm.Tests/Campaigns/CampaignGatePauseTests.cs` (add)

**Interfaces:**
- Consumes: `TenantAvailability.StatusAsync`, `TenantAvailability.IsActive` (Task 2).
- Produces: in `ResolveAsync`, before the entitlement check: `if (!systemText && !IsActive(await StatusAsync(db, ct))) return Block(…, SendGateReasons.TenantInactive)`. Every caller already handles `Blocked`: a single message fails with the reason, a campaign pauses and resumes through `GateBlockedSince`.

- [ ] **Step 1: Write the failing tests**
  - `Suspended_tenant_blocks_with_tenant_inactive_first`: even with no entitlement and no connection the reason is `tenant-inactive`.
  - `Closed_tenant_blocks`.
  - `System_text_is_not_blocked_by_status`: `systemText: true` on a Suspended tenant resolves as before.
  - `Claimed_send_completes_next_claim_blocked` (Review Focus 2): claim a message, suspend, record the provider outcome → `Sent`; claim a second message → `Failed` with `tenant-inactive`.
  - `Campaign_pauses_while_suspended_and_resumes_on_reactivation`: no `CampaignSend` rows written while suspended; after reactivation the recheck run sends.
- [ ] **Step 2:** Run `dotnet test tests/DealerPlatform.Crm.Tests --filter "FullyQualifiedName~ResolverGateTests|FullyQualifiedName~CampaignGatePauseTests"`. Expected: the new tests FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filter, then the full Crm suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(crm): sending gate blocks suspended and closed dealers`.

### Task 4: Leads are held while suspended and refused when closed

**Files:**
- Modify: `src/DealerPlatform.Data/Crm/LeadRawPayload.cs` (`Held`), `src/DealerPlatform.Crm/Intake/LeadIntake.cs`, `src/DealerPlatform.Crm/Handlers/LeadReconcileJobHandler.cs`, `src/DealerPlatform.Crm/Handlers/LeadReceivedHandler.cs`, `src/DealerPlatform.Crm/Contracts/CrmEvents.cs`, `src/DealerPlatform.Api/Endpoints/Crm/IntakeEndpoints.cs`, `src/DealerPlatform.Api/Endpoints/OpsEndpoints.cs` (`SetStatusAsync` schedules the release), `src/DealerPlatform.Crm/CrmServiceCollectionExtensions.cs`
- Create: `src/DealerPlatform.Crm/Intake/HeldLeadReleaseJobHandler.cs`
- Migration: only if a CHECK constraint lists the status values (check `LeadRawPayload`'s table definition; if it does, a new migration replaces the constraint)
- Test: `tests/DealerPlatform.Crm.Tests/Intake/HeldLeadTests.cs`, `tests/DealerPlatform.Crm.Tests/IntakeEndpointTests.cs` (add)

**Interfaces:**
- Consumes: `TenantAvailability` (Task 2).
- Produces:
  - `LeadIntake.AcceptAsync`: tenant `Suspended` and the lead parsed → row stored `Held`, **no** outbox event, **no** reconcile job; `IntakeResult.Status == Held`. A rejected (unparseable) lead is stored `Rejected` as today. Dedupe is unchanged (a resend of a held lead is `AlreadyReceived`).
  - Every public intake route (ADF HTTP, lead email, web form, and the manual `/api` entry cannot be reached while inactive anyway): after the route resolves, tenant `Closed` → the same response as an unknown address, nothing stored.
  - `LeadReceivedHandler`: an event for a tenant that is now inactive (a lead accepted just before suspension) sets the raw row `Held` and does not process it.
  - `LeadReconcileJobHandler`: a `Held` row is ignored (no re-enqueue, no Critical log).
  - `CrmEvents.ReleaseHeldLeadsJob = "crm.lead.release_held"`. `HeldLeadReleaseJobHandler : IScheduledJobHandler`: if the tenant is active, takes up to 200 `Held` rows ordered by `ReceivedAt, Id`, sets each `Received`, enqueues `crm.lead.received` from `ParsedJson` and schedules its reconcile job, all in one transaction; reschedules itself immediately while rows remain. If the tenant is not active it does nothing.
  - `SetStatusAsync`: after a change **to** Trial or Active, schedules `ReleaseHeldLeadsJob` for the tenant (RefId = tenant id). Safe to schedule twice.

- [ ] **Step 1: Write the failing tests**
  - `Suspended_intake_stores_held_and_enqueues_nothing`: one raw row `Held`; outbox and scheduled jobs empty.
  - `Closed_intake_answers_like_unknown_address`: same status code and body as a lead sent to an address that does not exist; no row.
  - `Lead_in_flight_at_suspension_is_held_not_processed`.
  - `Reconciler_ignores_held` (Review Focus 3): run the reconcile job for a held row three times; no re-enqueue, no Critical log (capture with `CapturingLoggerProvider`).
  - `Held_leads_release_once_in_order` (Review Focus 3): hold 450 leads, reactivate, run the release job until idle while two more leads arrive; 452 leads processed exactly once; the first 450 `crm.lead.received` events are in `ReceivedAt` order.
  - `Release_does_nothing_if_suspended_again`.
- [ ] **Step 2:** Run `dotnet test tests/DealerPlatform.Crm.Tests --filter "FullyQualifiedName~HeldLeadTests|FullyQualifiedName~IntakeEndpointTests"`. Expected: new tests FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filter, then the full Crm suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(crm): hold leads for suspended dealers, refuse for closed`.

### Task 5: Customer replies while a dealer is inactive

**Files:**
- Modify: `src/DealerPlatform.Crm/Messaging/InboundMessageService.cs`
- Test: `tests/DealerPlatform.Crm.Tests/InboundMessagingTests.cs` (add), `tests/DealerPlatform.Crm.Tests/Messaging/InactiveInboundTests.cs`

**Interfaces:**
- Consumes: `TenantAvailability` (Task 2). The system-text exemption from Task 3.
- Produces, in `HandleSmsAsync` and `HandleEmailAsync`, after opt-out, opt-in and HELP detection (those paths are unchanged in every state):
  - **Suspended**, ordinary message: sender matched to exactly one customer → the message is appended to that customer's conversation; **no** `crm.message.received` event (so no notification), no enrollment stop, no possible-revocation flag raised to staff, no auto-reply. Sender unmatched or ambiguous → the message is stored through `LeadIntake` as a `Held` raw lead (Task 4), which creates the customer and conversation on release. New outcome `InboundOutcome.HeldQuietly`.
  - **Closed**, ordinary message: nothing stored. New outcome `InboundOutcome.Dropped`.
  - Delivery status callbacks (`UpdateDeliveryStatusAsync`, `DeliveryCallbackService`) are unchanged in every state.
  - On reactivation nothing extra is needed for matched messages: they are already in the conversation.

- [ ] **Step 1: Write the failing tests**
  - `Stop_is_recorded_and_confirmed_while_suspended_and_closed` (Review Focus 1, theory over both states): `OptOut` row written; `SystemSmsRequestedEvent` enqueued; running `SystemSmsHandler` sends the confirmation through the provider fake.
  - `Help_is_answered_while_suspended`.
  - `Suspended_reply_from_known_customer_is_stored_without_notification`: one inbound `Message`; no `crm.message.received` in the outbox.
  - `Suspended_message_from_unknown_number_is_held_as_lead`.
  - `Closed_reply_is_dropped`: no `Message`, no raw lead.
  - `Delivery_status_applies_while_suspended`.
  - `Email_opt_out_recorded_while_closed`.
- [ ] **Step 2:** Run `dotnet test tests/DealerPlatform.Crm.Tests --filter "FullyQualifiedName~InactiveInboundTests|FullyQualifiedName~InboundMessagingTests"`. Expected: new tests FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filter, then the full Crm suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(crm): keep replies quietly while suspended, drop while closed`.

### Task 6: Impersonation sessions with scoped writes

**Files:**
- Create: `src/DealerPlatform.Data/Platform/ImpersonationSession.cs`; `src/DealerPlatform.Api/Auth/ImpersonationSessions.cs`, `ImpersonatedWriteMetadata.cs`; `src/DealerPlatform.Api/Endpoints/Ops/OpsImpersonationEndpoints.cs`
- Modify: `src/DealerPlatform.Api/Auth/TenantResolutionMiddleware.cs`, `RequestTenantContext.cs`, `ImpersonationWriteGuard.cs`, `ImpersonationAudit.cs`; `src/DealerPlatform.Api/Authorization/PermissionService.cs`; `src/DealerPlatform.Data/Platform/AuditLog.cs` and the audit interceptor that writes it; `src/DealerPlatform.Data/Auditing/` (`IRequestInfo` gains `string? OperatorSubject`, `Guid? ImpersonationSessionId`); `src/DealerPlatform.Api/Endpoints/Settings/SettingsEndpoints.cs`; `src/DealerPlatform.Api/Program.cs`
- Migration: `PlatformImpersonationSession` (table `platform.ImpersonationSession`, tenant-scoped with RLS, manifest ReadWrite; `platform.AuditLog` gains `OperatorSubject nvarchar(200) NULL`, `ImpersonationSessionId uniqueidentifier NULL`)
- Test: `tests/DealerPlatform.Platform.Tests/Api/ImpersonationSessionTests.cs`; existing impersonation tests must still pass unchanged except where this task says behaviour changes

**Interfaces:**
- Produces:
  - `ImpersonationSession : TenantEntity { string OperatorSubject; string Reason; DateTime StartedAt; DateTime ExpiresAt; DateTime? EndedAt; }`.
  - `POST /ops/tenants/{tenantId}/impersonation` body `{reason}` → 201 `{sessionId, expiresAt}`. Refused for a `Closed` tenant (409 `tenant-closed`). Audited `Ops:ImpersonationStart`.
  - `POST /ops/tenants/{tenantId}/impersonation/{sessionId}/renew` → 200 `{expiresAt}`: `min(now + 30 min, StartedAt + 8 h)`; 409 `impersonation-expired` once ended or past the maximum. Only the staff member who started it.
  - `DELETE /ops/tenants/{tenantId}/impersonation/{sessionId}` → 204, sets `EndedAt`. Audited `Ops:ImpersonationEnd`.
  - `ImpersonatedWriteMetadata` and `.AllowImpersonatedWrite()` endpoint extension. **Applied in this task only to `PUT /api/settings/{key}`.** Task 10 applies it to the admin endpoints it names.
  - Middleware rules while the `X-Impersonate-Tenant` header is present:
    - Tenant status: `Trial`, `Active` and `Suspended` may be impersonated; `Closed` may be impersonated read-only (GET/HEAD) and never written.
    - GET/HEAD: as today (no session needed). If a valid session header is also present, the request is marked with the session.
    - Any other method: allowed only if (a) the endpoint has `ImpersonatedWriteMetadata`, and (b) `X-Impersonation-Session` names a session whose `OperatorSubject` equals the caller, whose tenant equals the header tenant, with `EndedAt` null and `ExpiresAt` in the future. Otherwise 403 `forbidden`, with the `Impersonate` audit row still written, as today.
  - `RequestTenantContext`: `Guid? ImpersonationSessionId`, `string? ImpersonationReason`; `SetImpersonation(tenantId, subject, sessionId, reason)`.
  - `ImpersonationWriteGuard`: refuses unless `request.ImpersonationSessionId` is set **and** the current endpoint has `ImpersonatedWriteMetadata`.
  - `ImpersonationSecretAccessGuard`: unchanged. Secret reads stay refused whenever the header is present, session or not.
  - `PermissionService.GetForImpersonationAsync`: with a session, the read set plus `ImpersonationWritePermissions = { "crm.configure", "tenant.admin" }` at every rooftop; without, the read set only.
  - Audit: while a session is set, every `AuditLog` row the request writes carries `ActorTier = "Operator"`, `Reason` = the session's reason, `OperatorSubject` and `ImpersonationSessionId`. `UserId` stays null.
  - `PUT /api/settings/{key}` under a session calls `SettingsService.SetAsync` with `EditableBy.Dealer` (so Operator- and System-tier keys answer 403 as they do for a dealer). `SettingsService.SetAsync` gains an optional `AuditActor? auditAs` parameter used for the audit row instead of the tier-derived actor; the endpoint passes `new AuditActor("Operator", session reason)`.

- [ ] **Step 1: Write the failing tests**
  - `Bare_header_is_still_read_only`: PUT a setting with the header and no session → 403; nothing written.
  - `Session_allows_dealer_tier_setting_write`: 204; the `TenantSetting` row changed; its audit row has `ActorTier = Operator`, the reason, the operator subject and the session id.
  - `Session_cannot_write_operator_tier_setting` → 403, as for a dealer.
  - `Session_cannot_write_unmarked_endpoint`: any other non-GET `/api` route with a valid session → 403.
  - `Session_must_match_operator_tenant_and_be_live` (Review Focus 4, theory): expired; ended; another staff member's; a session for tenant A with header tenant B; malformed id → each 403, nothing written, one `Impersonate` audit row.
  - `Renew_extends_to_at_most_eight_hours`, `Renew_after_end_is_409`.
  - `Secret_reads_refused_even_with_session`: a marked write that tries to read a connection secret through `ConnectionSecretReader` fails closed.
  - `Suspended_tenant_can_be_impersonated_and_written`; `Closed_tenant_read_only_no_session` (start → 409; GET with header → 200; PUT → 403).
  - `Start_and_end_are_audited`.
- [ ] **Step 2:** Run `dotnet test tests/DealerPlatform.Platform.Tests --filter "FullyQualifiedName~Impersonation"`. Expected: new tests FAIL, existing pass.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filter, then the Data, Platform and Crm suites. Expected: PASS.
- [ ] **Step 5:** Commit `feat(api): impersonation sessions with scoped, audited writes`.

### Task 7: Dealer-owned accounts: entitlements, connections and key verification

**Files:**
- Modify: `src/DealerPlatform.Settings/EntitlementCatalog.cs`; `src/DealerPlatform.Crm/Messaging/Providers/ProviderConnectionService.cs`; `src/DealerPlatform.Api/Endpoints/Ops/OpsConnectionEndpoints.cs`; `src/DealerPlatform.Crm/Messaging/Usage/AllowanceGate.cs`; `src/DealerPlatform.Crm/Messaging/Twilio/TwilioProvisioning.cs` and `SendGrid/SendGridProvisioning.cs` (`SubaccountAsync`, `SubuserAsync` refuse in dealer-owned mode); `tests/DealerPlatform.Testing.Api/FakeProviders/*` (verification routes)
- Create: `src/DealerPlatform.Crm/Messaging/Providers/ProviderKeyVerifier.cs`
- Test: `tests/DealerPlatform.Crm.Tests/Messaging/Providers/DealerOwnedConnectionTests.cs`, `tests/DealerPlatform.Crm.Tests/Messaging/Usage/AllowanceTests.cs` (add)

**Interfaces:**
- Produces:
  - `EntitlementKeys.SmsDealerOwnedAccount = "sms.dealerOwnedAccount"`, `EmailDealerOwnedAccount = "email.dealerOwnedAccount"`; catalog entries Bool, default `"false"`. Granted at tenant level only: a grant with a `rooftopId` is refused (`Invalid("rooftopId", …)`).
  - `ProviderConnectionService.CreateAsync` gains `ConnectionOwnership ownership`. `Dealer` is accepted only when the channel's dealer-owned entitlement is true now; `Platform` only when it is false. Mismatch → `Conflict("account-mode-mismatch")`. For a `Dealer` Twilio connection, `ConfigJson` must carry `accountSid`.
  - `ProviderKeyVerifier`:
    - `Task<KeyVerification> VerifyAsync(ProviderKind provider, JsonElement config, ProviderCredentials credentials, CancellationToken ct)`.
    - `KeyVerification` is `Ok(string AccountRef)` or `Rejected(string ReasonCode)`.
    - Twilio: `GET /2010-04-01/Accounts/{accountSid}.json` with the supplied token (and, when an API key pair is supplied, a second GET with the key pair). Reason codes: `twilio-auth-failed` (401), `twilio-account-not-active` (status not `active`), `twilio-http-{status}`, `provider-unreachable`.
    - SendGrid: `GET /v3/scopes` with the key; requires `mail.send`, `user.webhooks.event.settings.update` and `whitelabel.read`. Reason codes: `sendgrid-auth-failed`, `sendgrid-scope-missing`, `sendgrid-http-{status}`, `provider-unreachable`.
    - Uses the existing typed provisioning clients and their 30 s timeout. Never logs or returns the credentials.
  - `ProviderConnectionService.PutDealerSecretAsync(PlatformDbContext db, Guid connectionId, ProviderCredentials credentials, string actor, CancellationToken ct) → Task<ConnectionWriteResult>`: connection must be `Ownership = Dealer`; validates shape (`ValidateCredentials`), verifies, and only on `Ok` stores the new secret version, sets `LastVerifiedAt`, clears `LastError`, and returns `AuthFailed` connections to `Active` if they were `AuthFailed`. On `Rejected`: `Invalid("credentials", reasonCode)`, previous secret untouched, `LastError` = the reason code. If the connection already has a secret and the verified `AccountRef` differs from the one recorded in `ConfigJson` (`verifiedAccountRef`), refuse with `Conflict("account-changed")`.
  - `PUT /ops/tenants/{id}/connections/{connectionId}/secret` routes dealer-owned connections through `PutDealerSecretAsync`; platform-owned ones behave as today.
  - `AllowanceGate.CheckAsync`: when the channel's dealer-owned entitlement is true it never returns `allowance-exceeded`. `UsageMeter` still counts and still raises the 80% and 100% alerts.
  - `TwilioProvisioning.SubaccountAsync` and `SendGridProvisioning.SubuserAsync` in dealer-owned mode → `ProvisioningResult.Problem` with code `account-mode-dealer-owned`.

- [ ] **Step 1: Write the failing tests**
  - `Dealer_owned_connection_needs_the_entitlement`; `Platform_connection_refused_when_dealer_owned`.
  - `Verified_keys_are_stored_with_hint_only`: response and audit carry the last 4 only.
  - `Rejected_keys_keep_previous_secret` (Review Focus 5): second PUT with keys the fake rejects → 400 with `twilio-auth-failed`; `SecretVersion` unchanged; a send still uses the first keys; captured logs and the audit row contain neither token.
  - `Keys_for_another_account_are_refused` (Review Focus 5) → 409 `account-changed`.
  - `Sendgrid_key_missing_scope_is_refused` → `sendgrid-scope-missing`.
  - `Provider_unreachable_is_reported_not_stored`.
  - `Dealer_owned_allowance_warns_but_never_blocks`: usage past the allowance; `CheckAsync` null; one `Crossed100` alert.
  - `Subaccount_step_refused_in_dealer_owned_mode`.
- [ ] **Step 2:** Run `dotnet test tests/DealerPlatform.Crm.Tests --filter "FullyQualifiedName~DealerOwnedConnectionTests|FullyQualifiedName~AllowanceTests"`. Expected: new tests FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filter, then the Platform and Crm suites. Expected: PASS.
- [ ] **Step 5:** Commit `feat(crm): dealer-owned provider accounts with verified keys`.

### Task 8: Bring-your-own Twilio: adopt what the dealer already has

**Files:**
- Create: `src/DealerPlatform.Crm/Messaging/Twilio/TwilioAdoption.cs`; `src/DealerPlatform.Api/Endpoints/Ops/OpsAdoptionEndpoints.cs`
- Modify: `src/DealerPlatform.Crm/Onboarding/OnboardingReconcilerJobHandler.cs` (skip platform-only checks for dealer-owned units), `src/DealerPlatform.Crm/Messaging/Twilio/TwilioProvisioning.cs` (`BusinessProfileAsync`, `BrandAsync`, `CampaignAsync`, `MessagingServiceAsync`, `NumberAsync` refuse with `account-mode-dealer-owned`; `TestSendAsync` works unchanged), `src/DealerPlatform.Api/Program.cs`, `tests/DealerPlatform.Testing.Api/FakeProviders/*`
- Test: `tests/DealerPlatform.Crm.Tests/Onboarding/TwilioAdoptionTests.cs`

**Interfaces:**
- Consumes: dealer-owned connection with a verified secret (Task 7); `OnboardingService.SetAsync`, `ProviderWebhookRouteService`, `WebhookPromotion` (Plan 4); `TwilioProvisioning.UnitConnectionAsync`, `LockResource`.
- Produces `TwilioAdoption` (all calls use the dealer's keys through `ConnectionSecretReader`, hold the tenant's SMS provisioning lock, and never create a brand, campaign, messaging service or number):
  - `Task<AdoptionCandidates> ListAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, CancellationToken ct)` → the account's messaging services, each `{sid, friendlyName, campaignStatus, numbers: [{sid, e164}], inboundRequestUrl, statusCallback}`. `campaignStatus` comes from the service's US A2P compliance record (`VERIFIED` means approved); a service with none has `campaignStatus = null`.
  - `Task<ProvisioningResult> AdoptServiceAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, string messagingServiceSid, bool replaceWebhooks, string actor, CancellationToken ct)`:
    - campaign not `VERIFIED` → `Problem("campaign-not-approved")`; service has no numbers → `Problem("no-numbers")`;
    - the service already has an inbound or status URL that is not ours and `replaceWebhooks` is false → `Problem("webhooks-would-be-replaced")` whose detail lists the current hosts (host names only);
    - otherwise: stages a webhook route, sets the service's inbound URL and status callback to it (with the same `#rc=5&rp=5xx,ct,rt` fragment Plan 4 uses), promotes the route once Twilio confirms, records `messagingServiceSid` and the campaign SID in `ConfigJson`, and marks the `SmsBrand` track steps `business-profile`, `brand`, `campaign`, `messaging-service` Done with detail `adopted`. `carrier-optout` stays manual.
  - `Task<ProvisioningResult> AdoptNumberAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, string phoneNumberSid, string actor, CancellationToken ct)`: the number must belong to the adopted service and not be another rooftop's sender; creates the rooftop's `ProviderSender` and marks `SmsRooftop` `number` Done. `test-send` and `live` then work as in managed mode.
  - Idempotent: repeating either call with the same SID returns `Ok` and changes nothing.
  - Routes (operator policy, refuse impersonation like the rest of `/ops`): `GET /ops/tenants/{id}/onboarding/sms/adoption?rooftopId=`, `POST …/sms/adopt-service` `{rooftopId?, messagingServiceSid, replaceWebhooks}`, `POST …/sms/adopt-number` `{rooftopId, phoneNumberSid}`.
  - `OnboardingReconcilerJobHandler`: for a dealer-owned unit it re-checks only that the adopted service still exists, still has our webhook URLs, and the campaign is still `VERIFIED`; drift sets the affected step's error (`adopted-service-missing`, `webhooks-changed`, `campaign-not-approved`) and, for the first two, takes the channel out of Live exactly as Plan 4 does for a failed managed step.

- [ ] **Step 1: Write the failing tests**
  - `List_shows_services_numbers_and_campaign_status`.
  - `Adopt_refuses_unapproved_campaign`, `Adopt_refuses_service_without_numbers`.
  - `Adopt_warns_before_replacing_foreign_webhooks`, then with `replaceWebhooks: true` succeeds.
  - `Adopt_marks_brand_steps_done_and_creates_nothing`: the Twilio fake records zero POSTs to brand, campaign, service-create or number-purchase routes.
  - `Adopt_number_creates_sender_and_send_goes_through_dealer_account`: a staff text is sent with the dealer's account SID in the request path.
  - `Inbound_and_status_callbacks_verify_with_the_dealer_token`.
  - `Number_of_another_rooftop_is_refused`; `Adopt_twice_is_idempotent`.
  - `Managed_steps_refused_in_dealer_owned_mode` (theory over the five provisioning calls).
  - `Reconciler_flags_changed_webhooks_and_takes_channel_out_of_live`.
- [ ] **Step 2:** Run `dotnet test tests/DealerPlatform.Crm.Tests --filter "FullyQualifiedName~TwilioAdoptionTests"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filter, then the full Crm suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(crm): adopt a dealer's existing Twilio messaging service`.

### Task 9: Bring-your-own SendGrid

**Files:**
- Create: `src/DealerPlatform.Crm/Messaging/SendGrid/SendGridAdoption.cs`
- Modify: `src/DealerPlatform.Crm/Messaging/SendGrid/SendGridProvisioning.cs` (`SubdomainAsync` refuses with `account-mode-dealer-owned`; `OwnDomainAsync`, `OwnDomainVerifyAsync`, `TestSendAsync` and the helpers that take `parentKey, subuser` gain a path that uses the dealer's key with no `on-behalf-of`), `src/DealerPlatform.Crm/Messaging/SendGrid/SendGridProvisioningClient.cs` only if a call shape is missing, `src/DealerPlatform.Api/Endpoints/Ops/OpsAdoptionEndpoints.cs`, `src/DealerPlatform.Crm/Onboarding/OnboardingReconcilerJobHandler.cs`
- Test: `tests/DealerPlatform.Crm.Tests/Onboarding/SendGridAdoptionTests.cs`

**Interfaces:**
- Consumes: dealer-owned SendGrid connection with a verified key (Task 7).
- Produces:
  - `SendGridAdoption.ConnectAsync(PlatformDbContext db, Guid tenantId, bool replaceWebhook, string actor, CancellationToken ct) → Task<ProvisioningResult>`: enables the signed event webhook in the dealer's account pointing at a staged route, stores the returned verification public key in `ConfigJson` (checked with `IsP256PublicKey`), promotes the route, and marks `EmailGroup` `subuser` and `subdomain` Done with detail `adopted`. If the account already has an event webhook to another host and `replaceWebhook` is false → `Problem("webhooks-would-be-replaced")`.
  - Route: `POST /ops/tenants/{id}/onboarding/email/adopt` `{replaceWebhook}`.
  - Dealer-owned email sends only from the dealer's own domain: `EmailGroup` `live` cannot be set Done until an `EmailGroupDomain` or `EmailRooftopDomain` track is `live`; the DMARC requirement of Plan 4's own-domain path applies unchanged. The shared-domain sender is never created in this mode.
  - Suppression sync and bounce clear (`SendGridSuppressionSync`, `EmailBounceClearHandler`) call the dealer's account with the dealer's key.
  - Reconciler: for a dealer-owned email connection, re-checks that the event webhook still points at us and is signed; drift → step error `webhooks-changed` and the channel leaves Live.

- [ ] **Step 1: Write the failing tests**
  - `Connect_enables_signed_webhook_and_creates_no_subuser`: the SendGrid fake records zero subuser or API-key creation calls and no `on-behalf-of` header on any call.
  - `Connect_warns_before_replacing_foreign_webhook`.
  - `Shared_domain_step_refused_in_dealer_owned_mode`.
  - `Group_cannot_go_live_without_own_domain`.
  - `Own_domain_flow_runs_in_dealer_account`, then a staff email is sent with the dealer's key.
  - `Event_webhook_verifies_with_dealer_public_key`.
  - `Bounce_clear_uses_dealer_key`.
  - `Reconciler_flags_changed_event_webhook`.
- [ ] **Step 2:** Run `dotnet test tests/DealerPlatform.Crm.Tests --filter "FullyQualifiedName~SendGridAdoptionTests"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filter, then the full Crm suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(crm): connect a dealer's own SendGrid account`.

### Task 10: Dealer administration API

**Files:**
- Create: `src/DealerPlatform.Api/Endpoints/Admin/AdminEndpoints.cs`
- Modify: `src/DealerPlatform.Api/Program.cs`; `src/DealerPlatform.Api/Authorization/PermissionRequirement.cs` (add `RequireTenantWidePermission(string code)`: the caller holds the code at every rooftop of the tenant, else 403); `src/DealerPlatform.Api/Endpoints/MeEndpoints.cs` (`/api/me` gains `isTenantAdmin`)
- Test: `tests/DealerPlatform.Crm.Tests/Api/AdminEndpointTests.cs`

**Interfaces:**
- Consumes: `OnboardingService.GetOverviewAsync`, `EntitlementService.ListAsync`, `UsageMeter`, `ProviderConnectionService.ListAsync` and `PutDealerSecretAsync` (Task 7), the third-party consent lead-source list (Plan 4), impersonation sessions (Task 6).
- Produces, all under `/api/admin`, all `RequireTenantWidePermission("tenant.admin")`:
  - `GET /overview` → `{status, trialEndsAt, channels: [{channel, accountMode, live}]}`.
  - `GET /onboarding` → the same track, unit and step shape as the ops onboarding GET, without operator-only fields (no internal error text: the reason code and the cleaned message only).
  - `GET /entitlements` → current and future periods, read-only.
  - `GET /usage?rooftopId=` → per channel `{periodStart, units, allowance, unlimited, blocksAtAllowance, crossed80At, crossed100At}`.
  - `GET /lead-sources` → approved third-party lead sources, read-only.
  - `GET /connections` → `[{id, channel, provider, rooftopId, ownership, status, secretHint, secretSetAt, secretSetBy, lastVerifiedAt, lastErrorCode}]`. Never a secret.
  - `PUT /connections/{connectionId}/secret` body `{credentials}` → 204. Only `Ownership = Dealer` (else 404). **Never under impersonation**: it does not carry `AllowImpersonatedWrite`, and the handler also returns 403 when `request.IsImpersonating`. `secretSetBy` is the user's id.
  - `GET /history?take=` → the last `take` (default 50, maximum 200) audit rows for settings, entitlements, connections and status, newest first: `{at, action, entityType, actor}` where `actor` is the user's display name, or the literal `"DealerDynamo staff"` when `ActorTier = Operator`. No Before/After JSON.
  - Impersonated reads work for every GET above (the read permission set gains nothing: with a session the caller holds `tenant.admin`; without a session these endpoints answer 403, so "view as dealer admin" always needs a session).
- No write here carries `AllowImpersonatedWrite` in this plan: under a session, staff change dealer settings through `PUT /api/settings/{key}` (Task 6) and everything else in the staff console.

- [ ] **Step 1: Write the failing tests**
  - `General_manager_is_refused_group_admin_is_allowed` (403 / 200 on `/overview`).
  - `Admin_at_only_some_rooftops_is_refused`.
  - `Connections_never_return_a_secret`: serialize the response and assert neither fake token appears.
  - `Dealer_can_put_keys_only_on_dealer_owned_connection`: platform-owned → 404.
  - `Keys_cannot_be_put_under_impersonation`: valid session → 403; secret unchanged.
  - `Staff_with_session_can_read_admin_area`, `Staff_without_session_cannot`.
  - `Usage_shows_no_blocking_for_dealer_owned`.
  - `History_names_staff_generically`: a setting changed under a session appears with actor `DealerDynamo staff` and no operator id.
  - `Other_tenant_sees_nothing`: a second tenant's admin gets only its own rows on every GET.
  - `Me_reports_is_tenant_admin`.
- [ ] **Step 2:** Run `dotnet test tests/DealerPlatform.Crm.Tests --filter "FullyQualifiedName~AdminEndpointTests"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filter, then the Platform and Crm suites. Expected: PASS.
- [ ] **Step 5:** Commit `feat(api): dealer administration endpoints`.

### Task 11: Staff dealer list and usage

**Files:**
- Modify: `src/DealerPlatform.Api/Endpoints/OpsEndpoints.cs` (`ListTenantsAsync`, `TenantSummary`)
- Create: `src/DealerPlatform.Api/Endpoints/Ops/OpsUsageEndpoints.cs`; `src/DealerPlatform.Data/Sql/Repeatable/113_usp_list_tenants.sql`
- Test: `tests/DealerPlatform.Platform.Tests/Api/OpsTenantListTests.cs`, `tests/DealerPlatform.Crm.Tests/Api/OpsUsageEndpointTests.cs`

**Interfaces:**
- Produces:
  - `platform.usp_ListTenants @Search NVARCHAR(100) = NULL, @Status NVARCHAR(32) = NULL, @IncludeClosed BIT = 0, @Skip INT = 0, @Take INT = 50`: `EXECUTE` for `dp_platform` only (inline grant beside the procedure, not in `security.ProcAccess`). Runs with no tenant in SESSION_CONTEXT. Returns one row per tenant: `Id, Name, Status, TrialEndsAt, CreatedAt, RooftopCount, SmsLive, EmailLive, SmsDealerOwned, EmailDealerOwned, TotalCount`. It reads tenant-scoped tables across tenants, so it is `WITH EXECUTE AS OWNER` and selects **only those columns**; review it as a security change. `@Take` is clamped to 1..200. `@Search` matches `Name` with `LIKE` (escaped).
  - `GET /ops/tenants?search=&status=&includeClosed=&skip=&take=` → `{total, items: [TenantSummary]}` where `TenantSummary(Id, Name, Status, TrialEndsAt, CreatedAt, RooftopCount, Sms: {live, dealerOwned}, Email: {live, dealerOwned})`. `Closed` tenants are omitted unless `includeClosed=true` or `status=Closed`. **This changes the response from an array to an object**; nothing but tests calls it today, update them.
  - `GET /ops/tenants/{id}/usage?rooftopId=` → the same shape as `/api/admin/usage`, one entry per rooftop when `rooftopId` is omitted.
  - `GET /ops/tenants/{id}` → the tenant's summary row plus its rooftops `[{id, name, timeZone}]`.

- [ ] **Step 1: Write the failing tests**
  - `List_hides_closed_unless_asked`.
  - `List_filters_by_status_and_search_and_pages`: 3 of 7 tenants match; `total = 3`; `take=2` returns 2.
  - `Search_treats_wildcards_literally`: a search for `%` matches only a tenant whose name contains `%`.
  - `List_reports_channel_live_and_dealer_owned`.
  - `List_procedure_is_not_executable_by_dp_app`: calling it on the App login fails with a permission error.
  - `Usage_per_rooftop_matches_meter`.
- [ ] **Step 2:** Run both filters. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filters, then the Data, Platform and Crm suites. Expected: PASS.
- [ ] **Step 5:** Commit `feat(ops): dealer list with status, filters and usage`.

### Task 12: OpenAPI document

**Files:**
- Modify: `src/DealerPlatform.Api/DealerPlatform.Api.csproj` (`Microsoft.AspNetCore.OpenApi`), `src/DealerPlatform.Api/Program.cs`, endpoint files only to add missing `Produces`/`WithName` metadata
- Create: `src/DealerPlatform.Api/Hosting/OpenApiSetup.cs`
- Test: `tests/DealerPlatform.Platform.Tests/Api/OpenApiTests.cs`

**Interfaces:**
- Produces:
  - `GET /openapi/v1.json`: served in Development and Test only (404 elsewhere), and to a build-time generator. Marked `SkipTenantResolution`, anonymous.
  - Every `/ops`, `/api/admin`, `/api/settings`, `/api/me` and `/api/account` operation has a unique `operationId`, typed request and success response schemas, and `application/problem+json` for errors. Public ingress (`/intake`, `/webhooks`, `/u`) is excluded from the document.
  - No schema, example or description contains a secret field's value; credential request bodies are described as write-only.

- [ ] **Step 1: Write the failing tests**
  - `Document_is_served_in_test_and_lists_admin_and_ops_routes`.
  - `Operation_ids_are_unique`.
  - `Public_ingress_is_not_documented`.
  - `Document_is_not_served_in_production`: an `ApiFactory` with environment `Production` answers 404.
  - `Every_documented_success_response_has_a_schema` for the route prefixes above.
- [ ] **Step 2:** Run `dotnet test tests/DealerPlatform.Platform.Tests --filter "FullyQualifiedName~OpenApiTests"`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the filter, then the Platform suite. Expected: PASS.
- [ ] **Step 5:** Commit `feat(api): OpenAPI document for the console and admin API`.

### Task 13: Operations guide and README

**Files:**
- Modify: `docs/operations/crm-intake.md`, `README.md`
- Create: `docs/operations/admin-console.md`

**Requirements:**
- `admin-console.md`, for DealerDynamo staff, in plain language: what each account status switches off and what stays on (the table from §7.2, including that STOP is always recorded and confirmed); how to suspend, reactivate and close, and that closing cannot be undone; what happens to leads and replies during suspension; how to view as a dealer administrator, what can and cannot be changed that way, and the 30-minute and 8-hour limits; managed versus bring-your-own accounts, what the dealer must already have in Twilio, the webhook-replacement warning, and what each new reason code means with the remedy (`tenant-inactive`, `account-mode-dealer-owned`, `account-mode-mismatch`, `account-changed`, `campaign-not-approved`, `no-numbers`, `webhooks-would-be-replaced`, `webhooks-changed`, `adopted-service-missing`, `twilio-auth-failed`, `twilio-account-not-active`, `sendgrid-auth-failed`, `sendgrid-scope-missing`, `provider-unreachable`, `tenant-closed`, `impersonation-expired`).
- `crm-intake.md`: a short section on held leads and the release job, linking to the new guide.
- `README.md`: the "Run it locally" section from Task 1 is accurate; one status line for this plan; a link to the new guide.
- No secrets, real domains or tenant ids.

- [ ] **Step 1:** Write the documents.
- [ ] **Step 2:** Check every reason code named in the guide exists in code: `grep -rn "<code>" src` for each. Expected: at least one hit each.
- [ ] **Step 3:** Run the full Data, Platform and Crm suites one last time. Expected: PASS.
- [ ] **Step 4:** Commit `docs: admin console operations guide`.
