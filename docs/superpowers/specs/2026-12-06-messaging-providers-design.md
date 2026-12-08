# Real SMS and Email Delivery: Twilio, SendGrid, Settings and Onboarding

Status: draft for approval · 2026-12-06 · follows Plan 3 (CRM backend, PR #3)

## 1. Intent

DealerDynamo's CRM already decides *what* to send and *whether* it may be sent. That covers TCPA consent, quiet hours, STOP/START, the CAN-SPAM footer, campaigns, reminders and cadences. But every message stops at a logging stub. This project makes texts and emails reach customers.

DealerDynamo operates the provider accounts for its dealers. Texting goes through Twilio and email through Twilio SendGrid. Each dealer group is onboarded step by step by DealerDynamo staff.

The project also introduces a proper settings model. Some properties are dealer-editable, and some are governed by the dealer's service contract and changeable only by DealerDynamo staff. The onboarding and settings backend must be ready for an admin interface that has not been designed yet.

Why now: the CRM's messaging features (reminders, cadences, campaigns, replies) are complete but deliver nothing. Real delivery is the next step to a usable product.

## 2. Goals

1. **Reliable delivery.** Messages reach customers via Twilio (SMS) and SendGrid (email), sent at most once from the customer's point of view.
2. **Per-dealer isolation.** DealerDynamo holds one Twilio parent account. Each dealer group gets its own Twilio **subaccount** (Twilio's recommended ISV architecture) and its own SendGrid **subuser**. Each dealer's numbers, usage, error rates and suspension are therefore separate.
3. **Encrypted credential storage.** Per-dealer provider credentials are stored in the database, envelope-encrypted, write-only (never returned) and audited (changes recorded, values never).
4. **Callbacks.** Delivery status, inbound texts (including STOP) and email events (bounces, spam complaints, unsubscribes) come back from the providers, are verified, are routed to the right tenant, and feed the CRM's existing status, consent and revocation logic.
5. **Settings catalog.** Every configurable property is defined once in code. The definition gives its type, default, scope (tenant/rooftop) and **who may change it** (Dealer / Operator / System).
6. **Entitlements.** Contract-governed limits and features (entitlements) are kept separately from settings, with effective dates and a contract reference. A dealer's setting can never exceed its entitlement.
7. **Onboarding state machine.** A backend state machine tracks each dealer and rooftop through registration, so sending is impossible until a channel is live. Operator endpoints drive it now; a future admin UI reads the same state.
8. **Allowances.** Monthly message allowances are metered per rooftop, with warnings at 80% and 100%. Non-essential sends are blocked at the limit.

## 3. Non-goals (deferred)

- Dealers bringing their own Twilio or SendGrid accounts. The connection table supports it, but no flow is built.
- The dealer-facing self-service onboarding UI and the admin/contract-management UI. That is a separate plan; this one builds only the backend it needs.
- Toll-free numbers, short codes, MMS, number porting, WhatsApp, voice.
- Dedicated sending IPs.
- Overage billing. At the allowance, sends are blocked, not billed.
- A second provider (Bird, Azure Communication Services, Mailchimp Transactional). The provider plug-in shape keeps these possible later.

## 4. Anti-goals (failure even if it "works")

- **A customer gets the same text or email twice** because a commit failed after the provider accepted the message.
- **Any provider secret appears** in logs, audit rows, API responses, the public repo, test fixtures that look real, or exception messages.
- **One dealer's traffic or complaints suspend or throttle another dealer.**
- **A message goes out on a channel whose onboarding isn't Live,** or for a rooftop whose contract doesn't include that channel.
- **A STOP received at Twilio is not reflected in the CRM's consent record.**

## 5. Approaches considered

| Approach | Trade-off | Outcome |
|---|---|---|
| Constant Contact, HubSpot | Marketing platforms. Neither can send one message composed by our system: Constant Contact sends campaigns to lists only, and HubSpot needs templates built in HubSpot, has no SMS, and charges for a transactional add-on. | Dropped by the user. |
| Mailchimp Transactional (email) | Fits per-message email. Paid add-on to a Mailchimp marketing plan; bulk campaigns through it may breach its terms. | Not chosen. |
| Bird (SMS and email, one key) | Simplest dealer setup. Less established ISV tooling than Twilio. | Deferred; a later plug-in. |
| Azure Communication Services only | Fits the Azure stack, with official .NET SDKs. But 10DLC registration is manual in the portal with no ISV API, the email quota is per subscription and low by default, and inbound traffic arrives through Event Grid. | Not chosen for v1; a later plug-in. |
| **Twilio SMS + SendGrid email, platform-operated subaccounts** | Twilio has ISV tooling: subaccounts per customer, and Trust Hub APIs for brand and campaign registration. Two products means two credential sets per dealer. | **Chosen.** |
| Dealer-owned Twilio accounts (BYO) | Matches "secrets in the database" literally, but most dealers have no Twilio account. | Deferred. Same table, no flow. |

The user also chose, on Fable's recommendation:
- texting and email both in this plan, with SMS sequenced first because 10DLC approval is the critical path;
- the onboarding and admin backend built now, with the UI later.

## 6. Decisions made by the user

1. **10DLC brand per tax ID.** A dealer group has one brand by default. A rooftop with its own EIN gets its own brand. (U-P4-1)
2. **Allowance.** Warn at 80% and 100%, then block non-essential sends until the next period or a contract change. (U-P4-2)
3. **Email domain.** A dealer may start on a shared DealerDynamo sending domain and switches to its own authenticated domain once DNS is verified. (U-P4-3)
4. **Who onboards.** DealerDynamo staff (operators) only in v1. Dealer self-service comes with the admin UI plan. (U-P4-4)
5. **Shared email reputation: a subdomain per dealer.** Each dealer group gets its own subdomain of the platform's shared sending domain, created automatically because DealerDynamo owns that DNS. One dealer's complaints don't damage the others' domain reputation. Sending IPs remain shared (dedicated IPs are deferred). (U-P4-5)
6. **One 10DLC campaign per brand unit.** All rooftops under one tax ID share one campaign and one messaging service holding every rooftop's number. Campaign samples and HELP replies name the brand, meaning the dealer group or the separately registered store. (U-P4-6)
7. **Consent captured by the dealer for automated and marketing texts.** `Automated` and `Marketing` SMS need consent the dealer collected itself (its own website, showroom, signed form). Consent that arrived with third-party leads (ADF posts) doesn't qualify, because carriers reject such campaigns. Replies and transactional texts are unaffected. Section 7.9 describes a narrow per-dealer Operator override with safeguards. (U-P4-7)
9. **Per-dealer configurability (Fable's breakdown, adopted).** "Configurable per dealership" mostly means Operator-tier overrides recorded as dated, audited entitlements. Few things are dealer settings, and compliance floors and internal plumbing stay fixed. See 7.9. (U-P4-8)
8. **Campaign audience scope** (Plan 3) stays a TenantSetting under its current key. It becomes **Operator**-tier, so dealers can't change it. It doesn't move to entitlements in v1.

## 7. Design

### 7.1 Send path: at most once (prerequisite, built first)

Today `MessageService.SendQueuedAsync` calls the provider before the DB commit. A failed commit or a transient error means a resend.

New flow:
1. **Claim.** In its own short transaction, move the message from `Queued` to a new status `Sending`, recording `SendingStartedAt`, `SendAttempt` and a lease. Commit.
2. **Call the provider** outside any DB transaction.
   - Neither provider is assumed to deduplicate sends. Our message id still goes into the per-message status callback URL (Twilio) and into `custom_args` (SendGrid), so callbacks can be matched to the message.
3. **Record the outcome.** In a second transaction, store the provider message id and set `Sent`, or `Failed` with an error classification.
4. **Reaper** (a scheduler job). It handles messages stuck in `Sending` past the lease, which means the provider call's outcome is unknown.
   - **Wait for the callback first.** If a status callback carrying our message id arrived, it settles the message.
   - **Twilio fallback lookup.** List the subaccount's messages filtered by To and From over a window around `SendingStartedAt`. Match on a body hash plus that window.
     - Exactly one match: `Sent`.
     - Clearly none after the window closes: retry-safe `Queued`.
     - Ambiguous, for example identical reminder bodies: unknown.
   - **SendGrid fallback.** The Email Activity API probably requires a paid add-on, and "not found" is unreliable soon after a send. v1 does **not** depend on it: anything still unresolved after the callback window is unknown.
   - **Unknown is never auto-resent.** It becomes `Failed` (`send-outcome-unknown`) with a timeline note.
5. **Error classification.** Each adapter maps provider errors to `Transient` (retry later) or `Permanent` (fail). Permanent covers invalid number, landline and Twilio 21610, the "recipient opted out at the carrier/Twilio" code. A 21610 also records a CRM `OptOut` (source `provider-optout`), which errs on the safe side. This replaces "permanent rejection retried forever" (a Plan 3 follow-up).

The scheduler path, the consumer path **and system texts** all use this flow. System texts are the STOP/HELP confirmations in `SystemSmsHandler`, which today send in the same transaction that marks them sent. They get the same claim and lease on `SystemSmsRequest`. They count toward usage but are never blocked.

**Quiet hours after hand-off.** Twilio queues messages above a campaign's throughput and can deliver them hours later. So every SMS sets Twilio's `ValidityPeriod` to the seconds left before the recipient's quiet hours begin (computed as in Plan 3, strictest zone). A message Twilio can't deliver in time expires instead of arriving late; an expired message becomes `Failed` (`expired-quiet-hours`). A claim inside quiet hours is deferred, which covers the 21:00 crossing deferred from Plan 3.

**Pacing.** Campaign batches are paced to the brand's registered throughput, taken from the campaign registration or set by the operator, rather than the fixed 1 s re-run.

### 7.2 Provider plug-ins

`ISmsProvider` and `IEmailProvider` stay. Today they are tenant-blind singletons; that changes:
- A new **`IMessagingProviderResolver`** returns the provider instance and its *connection* for a tenant, rooftop and channel.
- The adapters are `TwilioSmsProvider` and `SendGridEmailProvider`. The Logging stub remains for Development/Test and as the explicit "none" provider.
- `MessagingProviders.Validate` changes from "Logging only" to "provider choice comes from the connection table". A host-level kill switch (config) can force Logging everywhere.

Each adapter has two halves:
- a **sender**: send, plus status lookup for the reaper;
- a **callback translator**: verify signature → tenant → common events (`DeliveryStatusChanged`, `InboundSms`, `EmailEvent{bounce|spam|unsubscribe|delivered}`).

The common events feed the existing `InboundMessageService`, `RevocationService`, consent and status code. **No CRM logic moves into the adapters.**

### 7.3 Connections and secrets (Fable's design, adopted)

Settings are not used for secrets, because `TenantSetting.Value` is audited verbatim and dp_app can read and write it. New tables, under RLS with composite tenant FKs as usual:

```
integration.ProviderConnection          (IAudited)
  Id, TenantId, RooftopId NULL          -- NULL = tenant default; rooftop row overrides
  Provider (Twilio | SendGrid)          -- enum, extensible
  Channel  (Sms | Email)
  Ownership (Platform | Dealer)         -- Dealer reserved for BYO, unused in v1
  ConfigJson                            -- non-secret: subaccount SID, messaging service SID, subuser name, region (enum)
  Status (Draft | Active | Disabled | AuthFailed), LastVerifiedAt, LastError
  SecretVersion, SecretHint, SecretSetAt, SecretSetBy, RowVersion
  unique active connection per (TenantId, RooftopId-or-tenant, Channel)

integration.ProviderConnectionSecret    (NOT IAudited; ProcOnly; no dp_platform grant)
  Id, TenantId, ConnectionId, Version, Ciphertext varbinary(max), EncryptionKeyId, CreatedAt, RetiredAt

integration.ProviderSender              -- what a rooftop sends from
  Id, TenantId, RooftopId, ConnectionId, Channel, Address (E.164 number | from-address), IsDefault, Status

integration.ProviderWebhookRoute        -- outside RLS, ProcOnly (like InboundRoute)
  RouteKeyHash binary(32) PK, TenantId, ConnectionId, Provider
```

**Encryption.**
- Secrets use the existing per-tenant envelope encryption: AES-GCM under the tenant data key, which is wrapped by the Key Vault KEK.
- The new purpose is `integration.ProviderConnectionSecret.Credentials`. The AAD row id is the secret row's `Id`, which is new for every version.
- The plaintext is a JSON blob holding the subaccount **auth token**, plus an optional API key SID/secret for sending, and the SendGrid subuser API key. The auth token is always stored, because Twilio signs webhooks with it even when sends use an API key.
- Isolation note: DealerDynamo's parent Twilio credentials can read any subaccount's token. Per-dealer storage limits blast radius *within our system*; it doesn't add isolation from Twilio's side.

**API semantics.**
- PUT accepts a secret. GET returns only `SecretHint` (last 4) and `SecretSetAt`.
- Audit records the hint and version change.
- Each decrypt writes an audited `Read:Credentials`, throttled to once per cache load.

**Access.**
- The table is ProcOnly, with a procedure keyed on `SESSION_CONTEXT`.
- One `ConnectionSecretReader` class is the only code that decrypts.
- The API needs decryption too: Twilio webhook verification uses the subaccount auth token. This is accepted, because API and Workers share the dp_app login (see open question Q1).
- Impersonating operators never see hints and never trigger decrypts.

**Rotation.** A rotation inserts a new version row. The previous version stays valid for webhook verification for 24 h.

**Cache.** Decrypted secrets are cached in memory for at most 5 minutes, keyed by (ConnectionId, SecretVersion), and zeroed on eviction.

**Platform-level secrets** stay in Key Vault or env and never go in the DB or repo: the Twilio parent account credentials (for creating subaccounts and Trust Hub calls) and the SendGrid parent key (for creating subusers).

**Public repo.** No realistic `AC…`, `SK…` or `SG.` strings in tests or seeds; use obviously fake values.

### 7.4 Webhooks

- Each connection gets random 128-bit route keys, stored hashed.
- Callback URLs are `/webhooks/twilio/{routeKey}/sms|status` and `/webhooks/sendgrid/{routeKey}/events`. They are set on the subaccount's messaging service or number, and on the subuser's event webhook, when provisioning.
- On a callback:
  1. Resolve the route key to the tenant (ProcOnly proc).
  2. Load that connection's secret as the tenant.
  3. Verify the signature. Twilio: `X-Twilio-Signature`, HMAC-SHA1 over the exact configured public URL plus sorted form params, using the subaccount auth token. SendGrid: signed event webhook (ECDSA public key per subuser, stored in ConfigJson since it isn't secret).
  4. Translate and process.
- An unknown key or a bad signature returns 404, not 401, and counts toward the existing failure-only IP bucket.
- The public base URL is configured (`Webhooks:PublicBaseUrl`), never taken from forwarded headers.
- The existing generic signed endpoints (`/webhooks/sms/inbound|status` with `X-DP-Signature`) stay for the Logging/test provider.
- SendGrid signature checks use the raw body and the timestamp header, and reject timestamps outside a 5-minute window, so a replayed callback is refused.
- Inbound SMS from Twilio runs the existing three-tier opt-out detector and STOP/START logic unchanged. The CRM is meant to be the single source of truth for opt-outs. The fallback is designed in because Twilio's default STOP handling may only be switchable per account, through Twilio Support:
  - **Onboarding step "Carrier opt-out handling".** It records whether Twilio's default STOP handling is disabled for the subaccount, confirmed by Support or by API if available.
  - **If it is disabled:** the CRM sends its own confirmation, as in Plan 3.
  - **If it is still enabled:** the connection's `ConfigJson.providerHandlesStopReply = true` suppresses the CRM's confirmation text, so the customer doesn't get two. The CRM still records the opt-out.
  - **Either way:** a send rejected with Twilio 21610 records a CRM opt-out (see 7.1). A CRM re-opt-in that Twilio still blocks shows as Failed (`provider-optout`), with a note that the customer must text START.
- SendGrid events and their effects:

  | Event | Effect |
  |---|---|
  | `delivered` | `Delivered` |
  | `bounce` (hard: type `bounce`) | Contact point undeliverable (user decision 5): every email point of the tenant with the message's To address gets `UndeliverableAt` (event time) and `UndeliverableReason = hard-bounce`; message `Failed` (`bounce`), or, if already `Delivered`, it stays `Delivered` with a timeline note. Email to a flagged point fails at claim with `email-undeliverable` (every purpose, no provider call). Cleared by an address change, by staff (`DELETE /api/customers/{id}/emails/{emailId}/undeliverable`, audited; clears every point of the tenant with the address and, after commit, removes it from the subuser's bounce list only, never unsubscribes or spam reports), or by a dealer Written email opt-in for the address (same transaction as the consent; the suppression sync lifts the bounce list) |
  | `bounce` type `blocked` | `Failed` (`blocked`), retry-safe later |
  | `deferred` | No change (still Sent) |
  | `dropped` | `Failed` with SendGrid's reason. It is how we learn SendGrid suppressed the address. |
  | `unsubscribe` / `group_unsubscribe` | Email `OptOut` (source `provider-unsubscribe`), pause marketing |
  | `spamreport` | Email `OptOut` (source `provider-spam`), pause marketing |

- **Suppression sync.** When the CRM records a new Written opt-in for an address, the adapter removes it from the subuser's *unsubscribe* and *bounce* suppression lists: `DELETE /v3/asm/suppressions/global/{email}` (the global unsubscribe) and `DELETE /v3/suppression/bounces/{email}`, the address URL-escaped, sent `on-behalf-of` the subuser. It never removes a *spam report* suppression; that address stays dropped and shows as `Failed (dropped)`.

### 7.5 Settings catalog and entitlements

**`SettingDefinition` catalog (code).** Each entry has:
- `Key`, `Type`, `Default`;
- `Scope` (Tenant | Rooftop | Both);
- `EditableBy` (Dealer | Operator | System);
- a validator, which may reference the entitlement;
- `IsSecret`, which must be false. Secrets live only in connection tables, and the catalog refuses a secret key.

**Values.**
- `TenantSetting` remains the value store, with rooftop-then-tenant-then-default resolution.
- All writes go through `SettingsService`, which enforces the tier, the scope and validation. Unknown keys are rejected, which also fixes the Plan 3 note that unknown `CampaignAudienceScope` values couldn't be rejected.
- Audit adds the actor tier and a `Reason`, which is required for operator writes.

**Entitlements.** New table `platform.TenantEntitlement` (IAudited):
- columns: `Id, TenantId, RooftopId NULL, Key, Value, EffectiveFrom, EffectiveTo NULL, ContractRef, Reason, RowVersion`;
- operator-only writes;
- for a key at a time, the effective entitlement is the row whose period contains now (rooftop row, then tenant row, then catalog default);
- overlapping periods for the same key and scope are rejected.

**Effective value** = the dealer setting clamped by the entitlement.

| Property | Home | Notes |
|---|---|---|
| `sms.enabled`, `email.enabled` | Entitlement (included?) + Dealer setting (on/off) | Effective = both true |
| `sms.monthlyAllowance`, `email.monthlyAllowance` | Entitlement | per rooftop; metered |
| `sms.numbersPerRooftop` | Entitlement | |
| `CampaignAudienceScope` (existing key) | Operator setting | not an entitlement in v1 |
| `QuietHoursStart` / `QuietHoursEnd` (existing keys) | Dealer setting | may only narrow 08:00–21:00 (Plan 3 rule) |
| `email.senderDisplayName`, `sms.senderName` (HELP text) | Dealer setting | new keys |
| `PostalAddress` (existing key) | Dealer setting | required before email goes Live |
| `email.useOwnDomain` | System (derived from onboarding) | |

Existing Plan 3 keys (`QuietHoursStart/End`, `PostalAddress`, `CampaignAudienceScope`, `AppointmentReminderHours`, `LeadSlaMinutes`, and the others) are added to the catalog **under their current key names**, with tiers assigned. No renames and no data migration in v1. New keys use the dotted style.

**Endpoints.**
- Dealer: `GET/PUT /api/settings` (`crm.configure`, rooftop scope).
- Operator: `GET/PUT /ops/tenants/{id}/settings` and `/ops/tenants/{id}/entitlements` (dp_platform, operator role).
- A response shows each key's effective value, its source (default / tenant / rooftop / entitlement-clamped) and whether the caller may edit it.

### 7.6 Usage metering and allowance

- New `crm.MessageUsage (TenantId, RooftopId, Channel, PeriodStart, Units)`, incremented in the send path's outcome transaction for `Sent`. Periods are monthly in the rooftop's zone.
- **SMS is counted in segments**, which is how Twilio bills. The count comes from Twilio's `num_segments` on the send response, or is computed (GSM-7 vs UCS-2) when that is absent. **Email counts one per message.** Allowance entitlements are expressed in the same units.
- At claim time, a send whose purpose is `Automated` or `Marketing` is blocked when usage ≥ allowance. It becomes `Failed` (`allowance-exceeded`) with a timeline note, and campaigns skip that recipient with that reason.
- `Transactional` and `Conversational` messages (reminders, staff replies) and system texts (STOP/HELP confirmations) are **never** blocked by the allowance. That is a design call: blocking a legally required opt-out confirmation or an appointment reminder would harm the dealer more than the cost.
- Crossing 80% and 100% raises one realtime alert plus a timeline/ops note per period, with ids only. **Re-arming (user decision 2):** when the allowance is raised mid-period and usage is back below a threshold under the new allowance, that threshold is re-armed, so crossing it again raises a fresh alert (and re-stamps it). A dealer still at or past a threshold after the raise is not alerted again for it. The decision is made in the same atomic statement that adds the units, from its before/after values, so each crossing alerts exactly once under concurrency.

### 7.7 Onboarding state machine

**What exists per level:**

| Level | Twilio | SendGrid |
|---|---|---|
| Dealer group (tenant) | 1 subaccount | 1 subuser; 1 subdomain of the shared domain (U-P4-5) |
| Brand unit (group, or rooftop with own EIN, U-P4-1) | 1 Trust Hub secondary profile, 1 brand, **1 campaign, 1 messaging service** (U-P4-6), all inside the group's subaccount | — |
| Rooftop | its number(s), in its brand unit's messaging service | its From address on the group's subdomain or own domain |

A rooftop with its own EIN gets its own brand and campaign, but stays in the group's subaccount. It is not isolated from the group. That is my call: its credentials and billing belong with the group's contract.

`integration.MessagingOnboarding` tracks progress:
- one row per brand unit for the brand-level SMS steps;
- one row per rooftop for the number steps;
- one row per dealer group for the email steps, plus one per rooftop only when a rooftop uses its own domain;
- step columns: `Step`, `Status (NotStarted | InProgress | WaitingOnProvider | ActionRequired | Done | Failed)`, `ProviderRef`, `LastError` (no PII), `UpdatedAt`, `UpdatedBy`.

**SMS track:**
- *Brand unit steps:*
  1. Business profile: a Trust Hub secondary customer profile, using EIN, legal name, address and an authorized contact. The contact fields are PII and are encrypted with the existing purpose-based encryption.
  2. Brand registered. Public companies add an Authentication+ email-verification wait.
  3. Campaign registered: use case, sample messages and an opt-in description. The opt-in description describes **the dealer's own consent capture only** (U-P4-7).
  4. Messaging service configured (webhooks set).
  5. Carrier opt-out handling confirmed (7.4).
- *Rooftop steps:* number provisioned and added to the brand unit's messaging service → test send → Live.

**Email track:**
- *Dealer group steps:* subuser created → subdomain created and authenticated (we own the DNS, so this is automatic) → test send → **Live on DealerDynamo subdomain**.
- *Optional branch:* own-domain authentication requested (CNAMEs shown to the dealer) → verified → **Live on own domain**. This can be done per group or per rooftop.

**Consent rule (U-P4-7).**
- Consent records get a `CapturedBy (Dealer | ThirdPartyLead)` attribute.
  - Consent written from ADF/email lead intake is `ThirdPartyLead`.
  - Staff, web-form and inbound START consent is `Dealer`.
  - Existing rows are backfilled from their source.
- `ConsentPolicy` requires `Dealer` for `Automated` and `Marketing` SMS. The denial reason is `sms-consent-third-party`.
- **Third-party consent over the dealer's own (user decision 4).** A third-party consent is *strong* when it has a Written basis with evidence (IP or certificate), which only the authenticated tokened ADF route can produce (7.9 safeguard 2). When the contact point's latest row is a `Dealer` opt-in, the third-party opt-in (and its evidence) is skipped only when that dealer opt-in is Written with evidence (a non-empty `EvidenceRef`, the same test automated SMS uses), or when the third-party consent is not strong. So a strong third-party opt-in is written over a dealer Verbal, InboundInitiated or unproven Written opt-in and becomes the latest row (it is recorded at arrival time, its claimed consent date kept on the evidence record); a weak one never displaces any dealer opt-in. A third-party opt-in never overrides an opt-out.

**Advancing steps.**
- Steps advance on provider webhooks where they exist, plus a polling reconciler job (backstop, every 15 min) for brand and campaign status.
- Operators trigger each step through `/ops/tenants/{id}/onboarding/...` endpoints (U-P4-4).

**Gating.**
- `IMessagingProviderResolver` returns a provider only when the channel track is Live **and** the effective `*.enabled` is true. Otherwise sends are skipped with reason `channel-not-live`.
- Campaigns do not skip their audience when the gate is closed (user decision Q1). The campaign pauses: no recipient is recorded, it stays `Sending` and rechecks every 15 minutes (`Crm:Campaigns:GateRecheckDelay`), and it resumes where it stopped when the gate reopens. Only after 24 hours of continuous block (`Crm:Campaigns:GateMaxWait`, tracked in `crm.Campaign.GateBlockedSince`) are the remaining recipients skipped with the gate's reason, all in one run. A campaign message that the gate fails at its claim gives its recipient back to the campaign, which sends to them when the gate reopens. The allowance block is unchanged: campaigns skip at the allowance (7.6).
- The shared-domain From address must carry the dealer's display name and reply-to.

**Rejections.** Twilio or TCR rejections set `ActionRequired` with the provider reason code. Operators correct and resubmit.

### 7.8 Shared DealerDynamo email domain

- One platform-owned parent domain is configured in Key Vault/config (no domain names in the repo). Its DNS is managed through an `IDnsZoneClient` abstraction, with Azure DNS as the first implementation.
- Each dealer group gets `{tenant-slug}.{parent-domain}`, authenticated in SendGrid for that group's subuser. The SPF/DKIM CNAMEs are written automatically.
- Each rooftop sends from `{rooftop-slug}@{tenant-slug}.{parent-domain}`, with the display name set to the rooftop's name.
- `Reply-To` is the rooftop's crm inbound address, so replies reach the CRM through the existing email intake.
- **Sender source of truth (my call).** The existing `integration.InboundAddress` stays the routing truth for inbound texts, inbound email and receipts (ruling R5). `ProviderSender` records the provider-side object (number SID, messaging service, From address) and links to the rooftop's InboundAddress. Provisioning a number creates both, in one transaction.

### 7.9 What is configurable per dealership (U-P4-8)

Overrides are effective-dated `TenantEntitlement` rows, carrying a ContractRef, a Reason and an audit trail. They are not new catalog settings, unless the table below says "Dealer setting".

| Item | Class | Mechanism |
|---|---|---|
| Quiet-hours window | **Dealer setting**, stricter only | Existing `QuietHoursStart/End`; validated within 08:00–21:00 |
| Campaign pacing | System default (brand throughput); **Dealer** may only throttle down | `sms.campaignRatePerMinute` setting, clamped to brand throughput |
| Own email domain | **Dealer opt-in** | Allowed only after verified SPF/DKIM/DMARC; the platform subdomain stays as fallback |
| Allowance blocking of reminders and staff replies | System default (never blocked); **Operator override** | Entitlement `allowance.blockEssential` (hard ceiling for abuse or non-payment) |
| Separate Twilio subaccount for a rooftop with its own EIN | System default (group subaccount); **Operator override** | Entitlement `sms.separateSubaccount`, chosen at onboarding |
| Campaign per rooftop instead of per brand | System default (per brand); **Operator override** | Entitlement `sms.campaignPerRooftop`; extra fees, needs its own use case and vetting |
| `CampaignAudienceScope` | **Operator** setting | As in 6.8 |
| Third-party lead consent for Automated/Marketing SMS | System default (not allowed); **narrow Operator override** | See below |
| STOP/HELP never blocked; spam-report suppression never cleared; ValidityPeriod capped at quiet hours | **Fixed** | Compliance floors |
| Secret handling, event mapping, routing truth, allowance units, one brand per EIN, STOP behaviour derived from the subaccount's actual Twilio state | **Fixed** | Internal architecture, or required by carriers and providers |

**Third-party lead consent override.** The entitlement is `sms.allowThirdPartyLeadConsent`. It is defensible only for consent that **names that specific dealer**, never for shared or sold lists. It requires all of the following:
1. **Per-lead-source allowlist.** It names the providers (lead sources) whose consent is accepted. Consent from any other source stays `ThirdPartyLead`, which is ineligible.
2. **Proof stored per contact.** This means the disclosure text the consumer saw, a timestamp, and an IP address or a third-party certificate reference (for example a consent-certificate id). Consent without that proof stays ineligible. The proof lives in the existing consent `EvidenceRef` plus a new evidence record. Consent with this proof (strong, from the authenticated ADF route) is recorded even over a dealer opt-in that is not Written with evidence, and becomes the deciding row (7.7, user decision 4); a dealer opt-in that is Written with evidence is never displaced.
3. **Campaign registration that tells the truth.** The brand's campaign opt-in description includes this flow; the operator confirms it at enablement.
4. **Contract fields.** A contract reference and an indemnity acknowledgement are recorded on the entitlement row (`ContractRef`, `Reason`).
5. **Automatic kill switch.** A daily job checks each dealer's opt-out rate and carrier-complaint (spam) rate for texts sent on third-party consent. Above the configured thresholds, it ends the entitlement (`EffectiveTo = now`), pauses those sends, and alerts operators.
6. **Audit.** Who granted the override, when and why, through the IAudited entitlement.

The risk stays with DealerDynamo even with these safeguards. Per-brand campaigns contain carrier suspension, but carrier fines and reputation damage can reach the parent Twilio account, and TCPA exposure remains. The override is therefore off by default and Operator-only.

## 8. Constraints

- Everything in Plans 1–3 holds: RLS on `SESSION_CONTEXT`, composite tenant FKs, the security manifest, roll-forward migrations, frozen and hash-locked SQL, no PII in logs, If-Match on updates, 404 for out-of-scope rooftops, and no secrets in the public repo.
- Test containers request 4 CPUs (capped at the host).
- Provider HTTP calls go through typed `HttpClient`s:
  - timeouts: 10 s for sends, 30 s for Trust Hub;
  - **no automatic retry on POST sends** (retry is the send path's job);
  - retries allowed on idempotent GETs.
- Twilio and SendGrid are reached only at fixed base URLs. Regions are an enum and never a free URL (SSRF).
- The official Twilio and SendGrid .NET SDKs may be used if they support `HttpClient` injection and cancellation. Otherwise use thin hand-written clients. Builder's call.

## 9. Testing

- Unit-test the adapters against recorded or fake HTTP. No live calls in CI.
- An optional, skipped-by-default live smoke test reads test credentials from env (like the Key Vault test).
- Twilio test credentials and magic numbers may be used in that smoke test.
- Tests must cover:
  - signature verification, including tampering, wrong key and old key during rotation;
  - route-key resolution;
  - every common event mapping;
  - the reaper's outcomes (sent / not found / unknown);
  - allowance blocking by purpose;
  - entitlement clamping and effective dates;
  - tier enforcement on setting writes;
  - onboarding gating.
- Isolation tests cover the new tables.

## 10. Left to the builder

- Twilio and SendGrid SDK versus a hand-written client.
- The exact Trust Hub call sequence.
- Exact reconciler intervals.
- Enum and column naming within the sketches above.
- The order of tasks after the send-path fix, keeping SMS onboarding ahead of email.

## 11. Calls made in this design (not user decisions; check them)

1. **The API may decrypt connection secrets**, because Twilio webhook verification needs the auth token. Mitigations: the ProcOnly secret table and one reader class. No separate login in v1.
2. **The reaper relies on status callbacks, plus a Twilio body-hash lookup.** It does not use SendGrid's Email Activity API. Unknown outcomes fail and are never resent.
3. **Fallback if Twilio's STOP handling stays on** for a subaccount: suppress the CRM's confirmation and record opt-outs from error 21610.
4. **SMS allowance in segments**; email allowance in messages.
5. **Reminders, staff replies and STOP/HELP texts are never blocked by the allowance.** They are counted. Per 7.9, an Operator can cap reminders and staff replies for a dealer; STOP/HELP texts can never be capped.
6. **`ValidityPeriod` capped at quiet-hours start**; campaign pacing follows brand throughput.
7. **SendGrid `dropped`, `blocked` and `deferred` are mapped.** Re-consent clears unsubscribe and bounce suppressions, never spam reports.
8. **A rooftop with its own EIN stays in the group's subaccount** by default; an Operator can override this per 7.9.
9. **`InboundAddress` stays the routing truth**, with `ProviderSender` linked to it.
10. **No setting renames.** `CampaignAudienceScope` is an Operator-tier setting, not an entitlement.

## 12. Verify with Twilio and SendGrid before or during implementation

- Can Twilio's default STOP handling be disabled for 10DLC on subaccounts, and how? By API, or per account through Support?
- Does the Twilio Messages API offer any send idempotency? If it does, use it and simplify the reaper.
- The SendGrid plan tier and subuser cap for the expected dealer count. Assigning parent IPs when creating subusers.
- Can one parent domain's subdomains be authenticated for different subusers? Expected yes, but confirm.
- Signed event webhook keys per subuser, configured with `on-behalf-of`.
