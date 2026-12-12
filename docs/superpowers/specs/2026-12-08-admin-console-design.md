# Admin console and dealer administration: design

Date: 2026-12-08. Status: approved 2026-12-08.

Mockups: `docs/design/admin-console/` (staff dealer list, one onboarding wizard step, the dealer's provider-keys screen).

## 1. Intent

Plan 4 built SMS and email delivery, staff-run onboarding, settings, entitlements and usage, but only as an API. Nobody can use it without calling endpoints by hand. This project builds the first application screens:

- a **staff console** where DealerDynamo staff see every dealer, run onboarding as a step-by-step wizard, set contract limits, manage settings and change a dealer's account status;
- a **dealer administration area** where a dealership's administrators see the same areas for their own group, change what the contract lets them change, and enter provider keys when they bring their own account;
- **impersonation with a UI**, so staff can open the dealer administration area as the dealer to walk them through it or change settings for them.

It also adds a second way to connect a provider: the dealer **brings their own** Twilio or SendGrid account, alongside the platform-operated sub-account model that exists today.

This release is **internal**: only staff use it against real dealers. The first public release also needs staff-to-dealer chat, which is a separate project that follows this one (section 11).

## 2. Goals

1. Staff can take a dealer group from "contract signed" to "live on texting and email" without calling an API by hand.
2. Staff see every dealer's account status and onboarding state at a glance.
3. A dealer can use the platform's managed provider accounts or bring their own, per channel.
4. Dealer administrators can see their onboarding progress, contract limits, settings, usage and provider connection, and change what they are allowed to.
5. Staff can act as a dealer administrator, visibly and audited, without ever handling the dealer's keys through that route.
6. Suspending or closing a dealer actually switches the dealer off everywhere.
7. The front end sets the pattern (stack, sign-in, layout, components) that the dealership CRM screens and chat will reuse.
8. One command starts the whole system for local development (Aspire).

## 3. Non-goals

- Staff-to-dealer chat (next project; the layout reserves its place).
- Dealership CRM screens: leads, customers, conversations, campaigns.
- Dealer self-service onboarding. Staff run the wizard in both account modes.
- Billing integration. Account status is changed by staff by hand.
- Providers other than Twilio and SendGrid. The wizard is built so a provider is a choice, but only these two exist.
- Per-rooftop 10DLC campaigns (still deferred from Plan 4).
- A final visual brand. The look is a neutral working look.

## 4. Anti-goals

The release fails, even if every screen works, if any of these happen:

- A provider key is shown back, logged, audited by value, or reachable by staff while impersonating.
- Impersonation is not obvious on screen, or an impersonated change is not attributed to the staff member.
- A dealer can see or reach another dealer's data, in any screen or API.
- A suspended or closed dealer can still sign in, send, receive leads or serve a website.
- A customer's STOP is lost because the dealer was suspended.
- The UI lets staff mark a provider-backed onboarding step done with nothing behind it (Plan 4's rule stays).
- Any Plan 4 guarantee is weakened: at-most-once sending, consent rules, quiet hours, tenant isolation.

## 5. Approaches considered

**Front end.**

| Approach | For | Against |
|---|---|---|
| React + TypeScript single-page app over the existing JSON API | The API is already complete and built for a client app (ETags, problem details). Best fit for the rich screens the public release needs (inbox, campaigns, chat). Largest component ecosystem. | A second toolchain beside .NET. |
| Blazor | One language, shares types with the server. | Smaller ecosystem; rich interactive screens cost more; better for internal tools than a polished public product. |
| Server-rendered pages | Fastest for an internal tool. | Would be rebuilt before the public release. |

**Chosen by the user: React + TypeScript.** One app with two areas (staff console, dealer administration) sharing components; the area shown depends on who signs in.

**Account modes.** Platform-operated only (today), dealer-owned only, or both. **Chosen by the user: both, per dealer group and per channel.**

**Who runs onboarding for a bring-your-own dealer.** Dealer self-serve, or staff with the dealer only entering keys. **Chosen by the user: staff run the wizard; the dealer has one screen for keys.**

## 6. Decisions the user made

1. Onboarding is a step-by-step wizard, one step at a time.
2. Other providers will be offered in the same wizard in later releases.
3. A dealer can bring their own provider account or use a platform-operated sub-account. In bring-your-own mode the dealer's administrators enter the keys in an administrators-only settings area; keys are encrypted, stored in the database and usable only by the sending process.
4. Staff run the wizard in both modes.
5. The same areas (onboarding progress, contract limits, settings, provider keys, approved lead sources, usage and alerts) appear in the staff console and in the dealer administration area.
6. Staff can impersonate a dealer administrator to walk the dealer through settings or change them for the dealer.
7. Staff can chat with individual dealers; dealers cannot chat with each other. Chat is its own project, required for the first public release, built after this one.
8. This release is internal.
9. Front end: React + TypeScript.
10. The dealer list shows account status with four states: Trial, Active, Suspended, Closed. Suspended and Closed mean no sign-in, no sending, no incoming leads, website offline.
11. A customer's STOP reply is still recorded while a dealer is suspended or closed.
12. Aspire is to be used.
13. A dealer bringing their own Twilio account must already have a registered brand, campaign and numbers; onboarding connects them and creates nothing.
14. Ordinary customer replies are kept quietly while Suspended and dropped while Closed.

## 7. Design

### 7.1 Who sees what

| Area | Staff console | Dealer administrator |
|---|---|---|
| Dealer list with account status | All dealers; change status | Not shown |
| Onboarding | Run the wizard | Own progress, read-only |
| Contract limits (entitlements) | Set and end | Read-only |
| Dealer settings | Change for the dealer | Change, within contract limits |
| Provider connection and keys | Choose mode; replace or rotate keys | Bring-your-own only: enter and replace keys. Never shown back |
| Approved lead sources (third-party consent) | Manage | Read-only |
| Usage and alerts | Any dealer | Own |

Contract limits and approved lead sources stay staff-only to change: they are the contract and consent safeguards.

"Dealer administrator" is a tenant user holding the existing `tenant.admin` permission. Today only the `GroupAdmin` role template has it (`GeneralManager` deliberately does not), and that stays. The dealer administration area and its new API require `tenant.admin`. The existing `/api/settings` endpoints keep their current `crm.configure` check, so who can edit dealer settings does not change.

### 7.2 Account status

The platform already has `TenantStatus { Trial, Active, Suspended, Closed }` and `POST /ops/tenants/{id}/status`. Today it is checked on every signed-in request (cached up to 60 seconds), on the realtime hub and when impersonating, so an inactive dealer cannot use the application; but sending, lead intake and inbound processing ignore it. This project makes it mean what the user decided:

| State | Meaning | Sign-in | Sending | Incoming leads | Website | Inbound STOP |
|---|---|---|---|---|---|---|
| Trial | Live, not yet paying; has an end date | Yes | Yes | Yes | Online | Recorded |
| Active | Live and paid | Yes | Yes | Yes | Online | Recorded |
| Suspended | Off; can come back | No | No | Kept, not processed | Offline | Recorded |
| Closed | Off for good | No | No | Refused | Offline | Recorded |

Rules:

- Staff change status by hand, with a required reason; audited. A trial has an end date (a new nullable `TrialEndsAt` on the tenant, not the subscription's end date) shown in the list; nothing changes automatically when it passes.
- **Sending.** The sending gate (Plan 4's resolver) gains a first check: tenant not Trial or Active blocks with `tenant-inactive`. Campaigns pause through the existing gate-pause behaviour (recheck, resume, skip after 24 hours). STOP and HELP confirmations are the one exception: they are still sent while the dealer is inactive, as Plan 4 requires (legally required, never capped or blocked), and the opt-out is recorded.
- **Incoming leads.** Suspended: the raw lead is stored in a distinct held state and left unprocessed; the lead reconciler skips held leads (no retries, no "lead stuck" alarm); reactivating releases them in arrival order. Closed: intake answers as it does for an unknown address.
- **Inbound texts and provider webhooks.** Always accepted and verified. Opt-outs and delivery statuses are recorded in every state.
- **Ordinary customer replies (text or email), user decision.** Suspended: stored in the customer's conversation with no notifications, no lead creation and no automatic replies; the dealer sees them on reactivation. Closed: dropped; only opt-outs are recorded.
- **Website.** The Websites product has no serving logic yet. This project records the rule and exposes one check, `ITenantAvailability.IsOnlineAsync(tenantId)`, that website serving must use when it is built. Nothing else is built for websites here.
- **Staff access.** Staff can still open a suspended dealer in the console and impersonate its administrator. Impersonation refuses non-active tenants today; this changes to allow Suspended (read and the scoped writes of 7.5) and Closed (read only). A closed dealer is read-only to staff and hidden from the list unless filtered for.
- Reactivating a Suspended dealer restores everything; Closed cannot be undone from the console.

### 7.3 Account modes: managed and bring-your-own

A new entitlement per channel, set by staff: `sms.dealerOwnedAccount` and `email.dealerOwnedAccount` (true or false, default false, which means Managed). "DealerOwned mode" below means the entitlement is true.

**Managed** is Plan 4 unchanged: the platform creates a Twilio subaccount or SendGrid subuser and stores its key.

**DealerOwned:**

- The dealer administrator enters keys in the dealer administration area (Twilio: Account SID and Auth Token, which is always required because Twilio signs webhooks with it, plus an optional API key pair for sending; SendGrid: an API key). Staff can also enter or replace them from the staff console. Stored through the existing encrypted, write-only secret path; only the last four characters and the time and actor of the last change are ever shown.
- Saving runs a **verification** call against the provider (a harmless read) and records Verified or the failure reason code. Unverified keys cannot be used by the wizard.
- **Twilio: use what the dealer already has (user decision).** The dealer must already have a registered brand, an approved campaign, a messaging service and numbers in their own account. The wizard does not register a business profile, brand or campaign and does not buy numbers. Its texting steps become: keys verified; staff pick the existing messaging service and its numbers from a list read from the account; the platform checks the campaign is approved; the platform sets the inbound and status webhooks on that messaging service (showing what it will replace before doing so). If something is missing, the step says what the dealer must do in Twilio first.
- **SendGrid:** the wizard skips "create subuser" and runs signed event webhook and domain authentication inside the dealer's account. Provider objects are still found before being created and never blindly re-created.
- Mode is set per dealer group and per channel. Keys attach to the existing connection model: one connection for the group, or one per brand unit where a store has its own. The keys screen lists each unit that needs keys.
- Email in DealerOwned mode always uses the dealer's own domain (the existing own-domain path, DMARC required). The shared-domain subdomain is Managed only.
- **Usage** is still metered and shown. The allowance does not block in DealerOwned mode (the provider bills the dealer); warnings still fire if an allowance is set.
- Every Plan 4 safety rule applies unchanged: at-most-once sending, consent, quiet hours, STOP handling, signed webhooks, per-brand pacing.
- Switching a channel's mode after it is live is not supported in this release; staff must disable the connection and onboard again. The UI says so.

### 7.4 The onboarding wizard

One wizard per dealer group, with a tab per channel (Texting, Email) plus Contract limits and Settings. Each channel shows its steps down the side with status and the current step in the main area, one step at a time.

- Steps come from the server's onboarding state (Plan 4's tracks). The wizard never keeps its own idea of progress.
- Each step shows: what it does in plain words, the inputs it needs, its status, the last error as a readable message mapped from the reason code, and one primary action.
- Waiting steps (carrier review, domain validation) show "last checked", a "Check now" action and explain that the step advances by itself.
- A step that failed keeps its inputs and offers the remedy from the operations guide.
- "Next" is enabled only when the server says the step is Done.
- Steps vary by account mode (section 7.3) and by brand unit (a store with its own tax ID has its own texting steps; the wizard shows a unit switcher).
- Provider choice is shown as a selection with only Twilio (texting) and SendGrid (email) available, so adding a provider later adds a choice, not a new wizard.

### 7.5 Impersonation

Today an operator can send `X-Impersonate-Tenant` to make **read-only** requests as a tenant; all writes are refused, and secret reads are refused. This project adds a narrow, explicit write mode so staff can change dealer settings for the dealer.

- Staff start impersonation from the console by choosing a dealer and giving a reason. The server issues a short-lived **impersonation session** (default 30 minutes, renewable) bound to that staff member and tenant. Writes are allowed only with a valid session; the bare header stays read-only as today.
- Today an impersonated request has no user and holds a fixed read-only permission set, and two guards refuse all writes and secret reads whenever the header is present. A valid session replaces this with an explicit **impersonation write set**: a fixed list of permissions and endpoints (dealer settings, and the dealer administration API) that the session may write. The guards are reworked to allow those writes under a valid session; secret reads stay refused always.
- Settings changed while impersonating are limited to **Dealer-tier** keys, exactly what the dealer could change. Operator-tier settings and contract limits are changed in the staff console, not through impersonation.
- In effect staff act with the dealer administrator's reach **minus**: entering, replacing or reading provider keys; managing users, roles or sign-in methods; anything outside the dealer administration area's API. The server enforces the list; the UI hides what is not allowed.
- Every write is audited with actor tier Operator, the staff member, the reason and `onBehalfOf` the tenant. The dealer administration area's history shows these as "DealerDynamo staff".
- The screen shows a banner the whole time with the dealer's name and one action to stop. Stopping, or the session expiring, returns staff to the console.
- Suspended dealers can be impersonated; closed ones cannot be written to.

### 7.6 Sign-in and app shell

- One React app. Staff sign in with the existing operator sign-in (with two-factor); dealership users sign in with the existing account sign-in. After sign-in the app loads "who am I" and shows the staff console, the dealer administration area, or a "nothing here yet" page for dealership users who are not administrators (the CRM screens come later).
- Cookie authentication and antiforgery as the API already implements them. The app is served from the same origin as the API in production; in development the Vite dev server proxies to the API.
- Layout: side menu, content area, a reserved "Chat" entry (disabled, "coming") in both areas.
- A typed API client is generated from the API's OpenAPI description, so the front end cannot drift from the server. The API gains an OpenAPI document if it lacks one.
- Errors: the API's problem details are shown as readable messages; a stale edit (412) offers "reload and try again".

### 7.7 API additions

The UI uses the existing `/ops/...` and `/api/settings` endpoints. New server work:

- Dealer list for staff: extend `GET /ops/tenants` with status, trial end date, per-channel mode and onboarding summary, usage percentage, search, status filter and paging.
- Status change: require a reason; add the trial end date.
- Tenant status enforcement in sending, intake and the availability check (7.2).
- `sms.dealerOwnedAccount` / `email.dealerOwnedAccount` entitlements; DealerOwned provisioning paths; key verification (7.3).
- Dealer administration API under `/api/admin/...`, requiring `tenant.admin`: read onboarding progress, read entitlements, read usage and alerts, read approved lead sources, read connection status, put provider keys (DealerOwned only, never while impersonated).
- Usage and alerts read endpoints for staff and for the dealer.
- Impersonation sessions (7.5).
- `TrialEndsAt` on the tenant; held state for leads; impersonation allowed for Suspended and Closed tenants as in 7.2.

### 7.8 Aspire

An Aspire AppHost project and a ServiceDefaults project are added:

- The AppHost starts SQL Server, RabbitMQ and Redis as containers, runs the Migrator, then the API and Workers, and the React app through Aspire's Vite support, with connection strings and URLs wired between them.
- ServiceDefaults adds OpenTelemetry, health checks and service discovery to the API and Workers, visible in the Aspire dashboard.
- Aspire is for local development and for the dashboard in this release. Production hosting and deployment are unchanged.
- The automated tests keep using Testcontainers; they do not depend on the AppHost.

## 8. Constraints

- .NET 10, existing SQL Server row-level security, EF Core conventions, roll-forward migrations, security manifest grants.
- The repository is public: no secrets, real domains or tenant ids in code, tests or docs.
- No PII or secrets in logs, in the browser console or in front-end error reports.
- Accessibility: keyboard reachable, labelled controls, visible focus, contrast at WCAG AA.
- Works at laptop widths and narrows sensibly; phone layout is not a goal for the staff console.

## 9. What is left to the builder

- Component library and styling approach within React + TypeScript (prefer a small, accessible, well-maintained set).
- Routing, data fetching and form libraries.
- Exact wording of step descriptions and error messages, following the operations guide.
- Page-level layout details beyond the three mockups.
- Test tooling for the front end (component tests and a small set of end-to-end tests against the API with the fake providers).

## 10. Calls made (not decided by the user)

1. Contract limits and approved lead sources are staff-only to change; dealers see them read-only.
2. Account mode is an Operator-tier entitlement per channel, default Managed.
3. In DealerOwned mode the allowance warns but does not block.
4. DealerOwned email always uses the dealer's own domain.
5. Switching mode on a live channel is not supported in this release.
6. Impersonated writes need a time-limited session with a reason; the bare header stays read-only.
7. While impersonating, staff cannot touch keys, users, roles or sign-in methods.
8. Status changes are manual and need a reason; trials do not expire automatically.
9. Suspended: leads are kept and processed on reactivation. Closed: intake refuses.
10. STOP/HELP confirmations are still sent while a dealer is inactive (Plan 4's legal rule wins); the opt-out is recorded.
11. Website offline is delivered as a rule plus one availability check, since website serving does not exist yet.
12. The dealer administration area requires the existing `tenant.admin` (GroupAdmin only); settings edits keep `crm.configure`.
15. Impersonated settings writes are limited to Dealer-tier keys.
16. Bring-your-own keys follow the existing per-group / per-brand-unit connection model.
17. Trial end date is a new field on the tenant.
13. Aspire is added now, for development and the dashboard only; tests stay on Testcontainers.
14. Dealership users who are not administrators see a placeholder page until the CRM screens exist.

## 11. Next project: chat

Staff-to-dealer chat is required for the first public release. It will have its own design. This project prepares for it: one app shell with a reserved menu entry in both areas, the realtime hub already in the API, and the rule that a dealership never reaches another dealership.

Requirements the user has already given for chat (to be designed then, not built here):

- Staff can chat with individual dealers.
- A dealership's users can see a list of the other users in their own dealership with each one's current status (for example online or away), and chat with them.
- A dealership's users can chat with DealerDynamo staff.
- Users of one dealership can never see or chat with users of another dealership.

## 12. Decisions made during the build (8 to 9 Dec 2026)

These changed or added to the design above while the server groundwork (Plan 5) was built. The staff guide, `docs/operations/admin-console.md`, describes the result.

- **Campaigns pause without limit while a dealer is Suspended.** The 24-hour skip in 7.2 does not apply to `tenant-inactive`: a campaign pauses for as long as the suspension lasts and resumes on reactivation with its original content. A Closed dealer's remaining recipients are skipped at the campaign's next run (within about 15 minutes).
- **Follow-up sequences keep running during a suspension (user decision).** Each automated step that falls due is marked not sent (`tenant-inactive`) and the sequence advances, so a lead may use up its remaining steps before reactivation. Appointment reminders that fall due are not sent.
- **Consent rules still apply to replies kept while Suspended.** A known customer's reply is stored without notifying staff, but it is still checked for opt-out wording, flagged for review and auto-converted on the usual schedule, and it stops the customer's follow-up sequence. A message from an unknown sender is held and becomes a lead on reactivation.
- **No owner-rights database routines.** Status changes and the trial end date avoid `EXECUTE AS OWNER`, and there is no cross-tenant listing procedure. The staff dealer list reads each listed dealer in its own tenant context (at most 100 per page) and shows live stores out of total per channel instead of an onboarding summary; a row whose figures cannot be read says so. Usage is shown per dealer, not as a percentage in the list.
- **SendGrid keys need exactly eight permissions** (`mail.send`, `user.username.read`, `user.webhooks.event.settings.read`, `user.webhooks.event.settings.update`, `whitelabel.read`, `whitelabel.create`, `whitelabel.update`, `suppression.bounces.delete`). EU-region SendGrid accounts are not supported in this release.
- **Twilio refusals for inbound settings.** Connecting a dealer's messaging service is refused when it uses each number's own inbound webhook or delivers inbound texts by a method other than POST; the dealer changes it in Twilio. Once a service is connected, a different one cannot be connected; reconnecting the same one repairs changed webhooks.
- **Dealer-owned email goes live only after the test send and sign-off.** A store is live for email only when the dealer's account is connected, the store (or the group) has a verified own domain, the test email has been delivered and staff have signed off.
- **Staff need a session even to view the dealer administration area.** The bare impersonation header (read-only) does not reach it, because the area requires `tenant.admin` at every store, which only a session grants.
- **Expired sessions cannot be renewed.** A session is renewable only before it expires, by the staff member who started it, up to 8 hours from its start; any staff member can end any session.
- **R13: a released lead's response clock starts at release.** A lead held while the dealer was Suspended keeps its true arrival time, but its first-response deadline and its response time in reports start when the release job lets it go.
- **R14: the connection decides whether a channel is dealer-owned.** A non-disabled dealer-owned connection makes the channel dealer-owned and managed connections make it managed; the `*.dealerOwnedAccount` entitlement only permits creating a dealer-owned connection and decides only while the channel has none (allowance, provisioning refusals, adoption and the admin and staff views all use this one rule).
- **R15: switching a live channel's mode is refused at connect and needs engineering.** Adopting a Twilio service or connecting a SendGrid account over managed-era progress, or over steps adopted for another account, answers `mode-switch-not-supported` before any provider call.

The staff console plan (9 to 10 Dec 2026) made these decisions while building the screens. The [staff console guide](../../operations/staff-console.md) describes the result.

- **A trial end is a calendar day.** It is stored as the last second of that day in UTC and shown by its UTC date to every viewer, so every member of staff sees the same day wherever they are. A trial end must be a later day than today.
- **Changing a contract limit is one server operation.** Replacing a limit that is in effect or scheduled ends the old period exactly when the new one starts, in one transaction (`replaceEntitlement`); cancelling a scheduled change cancels it and extends the period before it back over it, also in one transaction (`cancelScheduledEntitlement`). A dealer is never left on the default by a half-done change. Every change needs a contract reference and a reason. The two account-mode limits cannot be changed here once the channel has a connection. Usage is shown per store.
- **Every staff change of a setting needs a reason**, whether or not the dealer could have changed that setting themselves. A store's own value can be cleared back to the group value with a reason (`opsClearSetting`); a group value can be changed but not removed. Texting and email on or off are per store only.
- **Approved lead sources are picked from the dealer's own lead sources** (a new list of them, `GET /ops/tenants/{id}/lead-sources`); the legal name is dropped. Removing one needs a reason. A Closed dealer's settings and sources are read-only in the console; the server does not refuse those writes yet (follow-up).
- **Onboarding wizard rulings.** A "Twilio account" step was added before the registration steps. Each store has "Take this store out of live" (its Go live step set back with a reason) and email has "Take email out of live"; marking the step done again puts it live. A store on its own registration can "Buy this store's own number" once its own messaging service exists: the console cannot tell whether that number was already bought, so it is confirmed as an additional number and guarded by one purchase at a time, the dealer's lock and the store's number limit. In bring-your-own mode, switching the dealer's connection on happens inside the Keys step, which is done only once the keys are verified and the connection is Active. Replacing webhooks needs consent that names every address to be replaced, built from a fresh read of the dealer's account. Verifying an own domain is a check, not a waiting step: the first check is confirmed, nothing re-checks by itself, and a success is live at once (in managed mode even before the test email and sign-off). Before a dealer-owned SendGrid connection is saved, staff are asked whether the account is in the EU region, and nothing is saved for an EU account. The STOP-reply setting of a dealer's own Twilio connection can be changed with a reason; a managed connection's is shown only.
- **What "Take out of live" does is the sending gate's rule**, the same for texts and email: single messages are marked not sent (`channel-not-live`) and not sent later; a sending campaign pauses, is checked every 15 minutes and resumes if the store is live again within 24 hours, after which its remaining recipients are skipped.
- **Unticked STOP setting while Twilio's own replies are on.** The platform always sends its own confirmation; whether Twilio delivers it (two confirmations) or refuses it (21610, recorded as not sent) is not confirmed, and all guides now say so.
- **The production build runs under the strict policy without errors.** Zod's compiled fast path is switched off (`jitless`), because its `new Function` probe is reported as a CSP violation, and the app has its own favicon. End-to-end smoke tests run against the local Aspire stack with the development operator; credentials come only from environment variables, except that the authenticator key may also come from the git-ignored `playwright/.auth/` file the suite writes when it sets the authenticator up.

The dealer administration plan (11 Dec 2026) made these decisions while building the dealer's area and "View as dealer admin". The [dealer administration guide](../../operations/dealer-admin.md), the [staff console guide](../../operations/staff-console.md) ("Viewing as a dealer") and the [staff guide to dealer accounts](../../operations/admin-console.md) describe the result.

- **A dealer enters the Auth Token (and optional API key), not the Account SID.** Staff save the Account SID when they create the connection, and the dealer's keys are checked against it. The keys page says "DealerDynamo set up this connection".
- **A dealer's keys do not switch a new connection on.** Staff switch it on in the staff console's Keys step; the dealer's page says DealerDynamo will.
- **No users and roles screen.** The server has no users or roles API; it needs its own plan.
- **"Usage" shows usage with its 80% and 100% marks**, shown only while usage is at or past them; there is no list of alerts and no live push.
- **A Closed dealer's area cannot be viewed as the dealer**, because the server refuses sessions for Closed dealers; "View as dealer admin" is not offered for them.
- **While viewing as a dealer, staff can change the dealer's settings and nothing else.** The server's impersonated write list stays exactly one endpoint (`PUT /api/settings/{key}`); the impersonation headers go only on the area's reads and that write, and the web client refuses them anywhere else at runtime.
- **Dealership users who are not administrators see the placeholder page**, general and sales managers included. (Superseded by the
  chat plan, 12 Dec 2026: they land on the chat area at `/chat`; see section 11 of the [chat design](2026-12-11-chat-design.md).)
- **A session is kept in the browser tab's memory only.** Reloading asks the server for the staff member's open session for that dealer and carries on; in the browser, nothing about a session is written to storage, the address or the console log.
- **Viewing does not extend itself.** The banner shows the time left and, with 5 minutes left, offers "Stay 30 more minutes" (up to 8 hours from the start). When it ends, staff are returned to the dealer's page with a notice. The time left is measured against the server's clock: a session the server lists as open is treated as open even when the browser's clock says it is over. A late renewal is refused 409 with problem type `impersonation-expired` and no `reasonCode`; a request in a stopped session is refused 403 with a `reasonCode`.
- **Rulings while building the server additions.** A dealer can clear a store's own value (a new grant through the manifest, with `Down`); history keeps one row per change, drops staff-console duplicates and shows a replaced limit as two rows (ended, granted); history carries `what`, `settingKey` and `rooftopId`, read in SQL so values never leave the database; the open-session list answers 404 for an unknown dealer and nothing for a Closed one; session refusals carry `impersonation-expired`, `impersonation-ended`, `tenant-closed` or `impersonation-invalid`, and a Closed dealer's write refusal carries `tenant-closed`.
- **Rulings on the area's client layer.** The impersonation-header check runs on the final method and address, against an exact list of ten operations pinned both ways to the OpenAPI document; one area provider removes every other area's cached data when the area, dealer or session changes, and drops late answers; screens cannot set their own query keys, freshness or refetching; in view-as mode there is no refetch on focus, reconnect or timer, and impersonated area reads are never retried automatically, because each attempt is audited (the staff console's own session-list reads keep the normal retry); empty or comma-separated header values are refused.
- **Rulings on the pages.** The menu's first entry is "Overview". Onboarding shows the dealer's step names per mode, six status words, a hidden step's message under the step that stands for it, "not in your contract" from the contract, own-domain steps in managed mode only once started, and unknown values by their code. Limits and usage use the staff words for "No limit" and "No", the account mode in the dealer's voice, "not in your contract" instead of the server's "unlimited", and two truthful sentences about what stops at an allowance. Settings: a switch the contract leaves out has no Change at a store whatever its stored value, with a link to the limits page; a versionless save reads again first and sends nothing if the row changed; an open panel is never closed by a background read; the reminder template is read only. Keys: refusals in the dealer's words, coupled to the server's codes by a test; the status pill comes from the connection's status; "Last changed {date} by {name}" as the server sends it, never "by you"; a disabled connection takes no keys; the 24-hour sentence is Twilio-only and says it covers only webhook signatures. History: the actor exactly as sent (never "You"), setting names in quotes, a contract limit's end change worded as such, a missing store as "a store not on your list", 50 entries and then up to 200 on "Show more".
- **Rulings on "View as dealer admin".** The entry is on the dealer list's Actions column and the dealer's page; the start form also opens at `/view-as/{dealer}` inside the staff console; leaving by navigation forgets the session in the tab but keeps it on the server, with a message saying how long it stays open (also after switching to another dealer); a stop that cannot be confirmed still leaves, with a message; other staff's open views are mentioned without names or a count; a start whose answer was lost is never adopted silently ("Carry on viewing" or "End it"); each forced stop says why in one sentence and "Anything you had not saved has not been saved."
- **Dealer-facing onboarding messages say "store" and "Messaging providers"**, not "rooftop" and "Connections".
- **A development-only file mail sink.** In Development, with `Account:DevelopmentMailFolder` set by the AppHost to a git-ignored folder, account emails are written there as one JSON file each (owner read and write only); the setting refuses to start in any other environment and the link is never logged. The end-to-end tests read invitations from it.
