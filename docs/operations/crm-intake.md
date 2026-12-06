# CRM intake, messaging and campaigns: operator guide

This guide is for the operator who deploys DealerPlatform's CRM module (Plan 3). It covers connecting lead providers (ADF over
HTTP and by email), the SMS provider's webhooks, consent and quiet hours, marketing campaigns and unsubscribe links, the job
scheduler and reporting. It ends with every setting the CRM needs, in one table.

> The repository is public. Never commit a signing key, connection string, vault name, tenant id, token or provider credential.
> Every value marked *secret* below comes from the environment (App Service / Container Apps settings, Key Vault references,
> pipeline variables) or from user secrets on a developer machine. The examples use placeholders such as `<token>` and
> `<your-mail-domain>`.

---

> ## Before connecting a real SMS or email provider
>
> **Today only the `Logging` providers exist.** They send nothing and write one log line per message: the channel, a generated
> provider id and a masked recipient (SMS: `**` plus the number's last two digits, for example `**67`; email: the recipient's domain
> only). Never the body, the sender or the rest of the address. `Crm:Sms:Provider` and
> `Crm:Email:Provider` accept only `Logging` (or unset); any other value stops both hosts at startup. Do not add a real provider
> until the following is done:
>
> - **Duplicate sends are possible today, for hours.** A send calls the provider *before* the database transaction that marks the
>   message `Sent` commits. If the process crashes, or the handler or the commit fails after the provider accepted the message,
>   the message is still `Queued`, and **every** retry calls the provider again. Nothing limits the *number* of resends, only how
>   long retries go on. There are two paths:
>   - **Consumer path** (`crm-messages`; every queued message is first sent here). A *transient* failure (a timeout, including a
>     `TimeoutException` from a provider client, a deadlock victim or a dropped SQL connection) goes back to the first retry queue
>     (5 s) without using up a retry, again and again, until its first transient failure is older than `Consumers:MaxTransientAge`
>     (**24 hours** by default). Then it is parked. Any other exception uses one of the `Consumers:RetryDelays` (5 s, 30 s, 5 min:
>     three retries, four attempts) and then parks the message. **Worst case: a resend attempt about every 5 seconds for 24 hours.**
>   - **Scheduler path** (`crm.message.send`, for an automated or marketing message deferred by quiet hours; the reminder, cadence
>     and campaign jobs queue messages, which then take the consumer path). A transient failure releases the job, so it runs again
>     at the next poll (`Scheduler:PollInterval`, 5 s) without counting the attempt, while the job has been due for at most
>     `Scheduler:MaxTransientAge` (**15 minutes**). After that each failure counts, with backoff
>     min(1 min × 2^(attempt−1), 1 h): 1, 2, 4, 8, 16, 32, 60, 60 and 60 minutes. The 10th failed attempt gives the job up. Each
>     backoff moves the due time, which opens a new 15-minute transient window. **Worst case: about 6.5 hours** (243 minutes of
>     backoff plus ten 15-minute transient windows), with resends at the poll rate inside each window.
> - **Required first:** a two-phase `Sending` state (marked and committed before the provider call), a reaper that resolves
>   messages stuck in `Sending`, and provider-side de-duplication on our message id (every `OutboundSms` / `OutboundEmail` carries
>   `MessageId`; pass it as the provider's idempotency key).
> - A Transactional SMS (for example an appointment reminder) that reaches the send step after the 21:00 boundary is marked
>   `Failed` (`quiet-hours`) rather than delivered late. The same `Sending` gate is the place to defer it instead.

---

## 1. Lead intake: ADF/XML over HTTP

Providers that post ADF/XML directly use one URL per rooftop:

```
POST https://<api-host>/intake/adf/<token>
Content-Type: application/xml        (or text/xml)
```

### Tokens: issuing and rotating

- A token is **32 lower-case hexadecimal characters** (for example a GUID formatted without dashes). It is a bearer secret:
  whoever holds it can post leads to that rooftop. Send it to the provider over a secure channel; never put it in a ticket or a
  chat log.
- Tokens are inbound addresses of kind `Webhook` with purpose `leads`. Only the platform assigns them (dp_app cannot). A platform
  operator issues one from the operator console:

  ```
  POST /ops/tenants/<tenantId>/inbound-addresses
  { "rooftopId": "<rooftopId>", "kind": "Webhook", "address": "<token>", "purpose": "leads" }
  ```

  The call is audited in the tenant (`Ops:AssignInboundAddress`). An address that is already active anywhere is refused (409).
- **Rotation:** issue a new token for the rooftop, give the provider the new URL, and once the provider has switched, retire the old
  one. Retiring is the procedure `integration.usp_RetireInboundAddress @InboundAddressId = <id>`, run on the platform login
  (dp_platform) with the tenant in `SESSION_CONTEXT` (there is no console endpoint for it yet). A retired token answers 404 at once,
  and the same value can be assigned again later.

### Limits and responses

Checks run in this order:

| Check | Answer |
|---|---|
| More than 300 requests a minute from one client IP (an IPv6 client counts by its /64) | `429` with `Retry-After` |
| Token not 32 lower-case hex, or not an active `Webhook` address | `404` |
| More than 60 requests a minute for one token | `429` with `Retry-After` |
| Content type not `application/xml` or `text/xml` | `415` |
| Body larger than 1 MiB (by `Content-Length`, or while reading) | `413` (nothing stored) |
| Body shorter than its `Content-Length` | `400` (nothing stored) |
| Body sent slower than Kestrel's minimum data rate (240 bytes/s after 5 s by default) | `408`, or the connection is aborted |
| New payload, stored | `202 {"rawPayloadId": "..."}` |
| The same bytes again (a provider retry or double post) | `200 {"rawPayloadId": "...", "duplicate": true}` (one lead) |
| Stored but rejected (not ADF, DOCTYPE or entities, bad encoding, no phone or email, ...) | `422` problem `https://dealer-platform/errors/adf-rejected` with the reason code and `rawPayloadId` |
| Database unavailable | `503` with `Retry-After: 30`: the provider should retry |

Every payload that gets a 2xx or a 422 has been durably stored first (`crm.LeadRawPayload`), parsed or not, so staff can reprocess
it. A 2xx is never sent before the raw payload commits. Reason codes are fixed slugs: `xml`, `doctype`, `encoding`, `io`,
`too-large`, `no-contact-point`, `parse-error`.

Leads are then processed asynchronously by the Workers host (`crm-leads` consumer): matched to an existing customer by
normalised phone and email, de-duplicated against the same customer's leads within 72 hours, routed round-robin by the rooftop's
routing rules, and enrolled in the matching sales process. The assigned user is alerted in the browser through SignalR.

---

## 2. Lead and CRM email: the mail relay

Inbound email reaches the platform through a mail relay that you operate (an SMTP service that accepts mail for your inbound
domain and posts each message over HTTPS):

```
POST https://<api-host>/webhooks/email/inbound
X-DP-Recipient: <envelope recipient>
X-DP-Signature: <hex HMAC-SHA256>
Content-Type: message/rfc822
<the raw RFC 5322 message, exactly as received>
```

### Addresses

Each rooftop can have two kinds of email address, both inbound addresses of kind `Email`, assigned by an operator through the same
console endpoint as tokens:

| Purpose | Suggested form | What happens |
|---|---|---|
| `leads` | `leads-<rooftop-code>@in.<your-mail-domain>` | Lead providers email ADF here. The ADF part is extracted in memory and goes through the same intake as section 1 (source `adf-email`). A message with no ADF is stored rejected (`no-adf`). |
| `crm` | `crm-<rooftop-code>@in.<your-mail-domain>` | Customer replies. Threaded into the customer's conversation; opt-out keywords apply (section 4). This address is also the **sender** of the rooftop's outbound email; without one, email to customers fails with `no-sender-address`. |

The form is a convention, not enforced. Addresses are stored lower-case. Any other purpose value is accepted by the database
but ignored on arrival (202, nothing stored, counted).

### What the relay must do (ruling R28)

- **Post once per envelope recipient.** A message addressed to three of our addresses is three posts. Each post carries
  **exactly one** `X-DP-Recipient` header with that one SMTP envelope recipient (`RCPT TO`). The value must be 1 to 320
  characters, each in the ASCII range `!` (0x21) to `~` (0x7E), and **no comma**. Spaces, tabs, control characters and any
  non-ASCII character are refused. Never send a comma-joined list of recipients, and never repeat the header: both answer 400.
- **Route only on the envelope.** The platform routes on `X-DP-Recipient` alone. The `To`, `Cc`, `Delivered-To` and
  `X-Original-To` headers inside the message are written by the sender and are **ignored for routing**.
- **Sign the recipient and the body together.** `X-DP-Signature` is the hex encoding (64 characters, either case) of
  HMAC-SHA256 keyed by the UTF-8 bytes of `Crm:Webhooks:SigningKey`, computed over:

  ```
  UTF-8(recipient) + "\n" + body
  ```

  where `recipient` is the exact `X-DP-Recipient` value and `body` is the raw request body bytes. So the recipient cannot be
  changed in transit without the key.
- Exactly one `X-DP-Signature` header, well formed, is required.

### Limits and responses

| Situation | Answer |
|---|---|
| The client IP has had 120 failed requests in the last minute | `429` with `Retry-After` |
| Missing, repeated or malformed `X-DP-Signature` | `401` |
| Missing or repeated `X-DP-Recipient`, or one with invalid characters (see above) | `400` |
| Body larger than 10 MiB (by `Content-Length`, or while reading) | `413` |
| Body shorter than its `Content-Length` | `400` (`The body does not match its Content-Length.`) |
| Body sent slower than 4 KiB/s after the first 5 seconds | `408`, or the connection is aborted |
| Signature does not verify | `401` |
| Unknown recipient, or an address with another purpose | `202`, nothing stored |
| `leads`: stored (accepted or rejected) | `202`; a rejection answers `{"rawPayloadId", "status": "rejected", "reason"}`: a relay cannot fix content, so it gets no 4xx to retry or bounce |
| `crm`: handled, or a message that cannot be handled (stored in `crm.InboundFailure` for staff) | `202` |
| Database unavailable | `503` with `Retry-After: 30`: retry later |

**Per-IP limit (ruling R29).** Only failed requests (the 400s and 401s above) count toward the per-IP limit. All legitimate mail
comes from the relay's few egress addresses, and R28 multiplies the posts, so successful posts are never throttled. A relay that
keeps failing signature checks (wrong key, a proxy that rewrites the body) locks itself out for a minute at a time.

---

## 3. SMS provider webhooks

Configure the SMS provider (or an adapter in front of it) to post JSON to:

```
POST https://<api-host>/webhooks/sms/inbound     {"from": "...", "to": "...", "body": "...", "providerMessageId": "..."}
POST https://<api-host>/webhooks/sms/status      {"providerMessageId": "...", "status": "...", "from": "..."}
X-DP-Signature: <hex HMAC-SHA256 of the raw body, keyed by Crm:Webhooks:SigningKey>
Content-Type: application/json
```

- **Signature:** hex HMAC-SHA256 of the raw request body (no prefix), keyed by the UTF-8 bytes of `Crm:Webhooks:SigningKey`.
  Exactly one header, 64 hex characters. Comparison is constant-time. Most providers sign with their own scheme, so in practice an
  adapter verifies the provider's signature and re-signs with ours.
- **Inbound** (`/inbound`): `to` is **our** number, the rooftop's inbound address of kind `Sms`, purpose `crm`, stored in E.164
  (`+15551234567`). The tenant comes only from `to`. `from` is the customer. `providerMessageId` makes the call idempotent: a
  resend writes nothing.
- **Status** (`/status`): `from` is **our** sending number (ruling R5); the tenant comes from it. `status` values: `delivered`
  → Delivered; `failed` or `undelivered` → Failed; anything else is ignored.
- Our numbers are assigned like other addresses: `{"kind": "Sms", "address": "+1<number>", "purpose": "crm"}`. A rooftop's `crm`
  SMS number is also its sending number; without one, SMS to customers fails with `no-sender-address`.

| Situation | Inbound | Status |
|---|---|---|
| 120 failed requests a minute from the client IP | `429` | `429` |
| Missing, malformed or wrong signature | `401` | `401` |
| Body larger than 64 KiB | `413` | `413` |
| Body shorter than its `Content-Length` | `400` | `400` |
| Body sent slower than Kestrel's minimum data rate | `408`, or aborted | `408`, or aborted |
| Unknown number, malformed JSON, unknown message id, ignored status | `202` | `204` |
| Handled | `202` | `204` |
| A message that cannot be handled deterministically (stored in `crm.InboundFailure`) | `202` | n/a |
| Transient database failure | `503` with `Retry-After` | `503` |

Without `Crm:Webhooks:SigningKey` every signed webhook (email and SMS) is refused with 401. Only the API reads and validates this
key (the Workers host does not use it). Outside the Development and Test environments the API refuses to start without it; in every
environment, a key that is set must be at least 32 bytes (section 8).

---

## 4. Consent and quiet hours

> Legal or compliance review is advised before going live. Open items for counsel include state "mini-TCPA" laws (for example
> stricter calling hours, limits on message frequency, and the quiet-hours rules of particular states), the wording of consent
> capture on dealership forms, and record retention.

### Purposes

Every outbound message has a purpose:

| Purpose | Examples | SMS needs | Quiet hours |
|---|---|---|---|
| `Transactional` | appointment reminders | latest consent for that number is `OptIn` (any basis) | SMS: yes; email: no |
| `Conversational` | a salesperson's reply | latest consent `OptIn` (any basis) | SMS: yes; email: no |
| `Automated` | sales-process cadence steps | latest consent `OptIn` with basis `Written` and evidence | yes |
| `Marketing` | campaigns | latest consent `OptIn` with basis `Written` and evidence | yes |

Email is refused only when the latest consent for the address is `OptOut`.

### Consent bases

Consent rows are append-only; the latest row for exactly that phone number or address wins. The basis is set by the code path
that records it, never by the caller: `Written` (for example a web form with its consent text, recorded with evidence), `Verbal`
(staff-recorded), `InboundInitiated` (the customer texted first, or texted START).

### Quiet hours

SMS of every purpose, and automated and marketing email, are sent only between **08:00 and 21:00** local time. The window is
checked in **every** zone the recipient's phone number maps to (from its area code) **and** in the rooftop's zone; a send is
allowed only when it is inside the window in all of them, DST included. The `QuietHoursStart` / `QuietHoursEnd` tenant settings
(`HH:mm`, rooftop row first, then the tenant row) can only **narrow** the window: values outside 08:00 to 21:00 are clamped to it.
Automated and marketing sends outside the window are deferred to the next allowed moment; a transactional or conversational SMS
is refused instead of being delivered hours later.

The rooftop zone is the `TimeZone` tenant setting (a Windows time zone id, for example `Eastern Standard Time`; the rooftop row
overrides the tenant row). Onboarding sets it. **A rooftop without a time zone cannot send:** a staff send fails, and scheduled
sends (cadence steps, reminders) fail and are retried with backoff until they are given up after 10 attempts. There is deliberately
no fallback to UTC, which would move quiet hours by several hours.

### STOP, START and HELP (SMS)

- **Opt-out keywords** (the whole message, case and punctuation ignored): `stop`, `stopall`, `stop all`, `unsubscribe`, `cancel`,
  `end`, `quit`, `revoke`, `opt out`, `optout`, `alto`, `parar`, `cancelar`, `baja`. Explicit phrases in a short message ("stop
  texting me") also opt out. The number is opted out at once for every SMS purpose in the tenant (email is not affected), automated
  cadence steps stop, already queued messages are refused when they reach the send step, and one confirmation text is sent.
- **Re-opt-in:** `start`, `unstop` or `yes` from an opted-out number records an `InboundInitiated` opt-in. That restores
  transactional and conversational texts only; automated and marketing texts need new written consent.
- **Staff cannot undo an opt-out.** Once a number or address is opted out, an opt-in recorded by staff
  (`POST /api/customers/{id}/consents`, or the consent block of a manually entered lead) is refused: the endpoint answers 409
  `opted-out`. A manual lead is still created, with a timeline note saying the opt-in was not recorded. Only the customer's own
  START/unstop/yes, or a web form's written consent (which carries its form submission as evidence), opts the point back in. An
  opt-out recorded through `/consents` behaves like the "customer asked to stop" button: it confirms an open possible
  revocation and stops automated cadence steps.
- **HELP:** a canned reply with the rooftop's name and number.
- Email: an opt-out keyword in the subject or the first line of a reply opts the address out (no confirmation email).

### Possible revocations

A message that might be an opt-out but is not clear (an opt-out word inside a longer sentence, "wrong number", "who is this", a
phrase asked as a question) raises a **possible revocation** flag for staff. While a flag is open, automated and marketing sends
to that number are paused; transactional and conversational ones continue. Staff confirm (opt out) or dismiss it. If nobody acts
within **2 business days** (rooftop zone), a phrase-based flag becomes an opt-out automatically; the other kinds are escalated to
managers and stay open, so the pause continues until someone decides. A later START closes the flag.

---

## 5. Campaigns and unsubscribe links

Required configuration, in the API **and** the Workers host (Workers issue the links when it sends a campaign):

- `Crm:Unsubscribe:SigningKey` (*secret*, at least 32 bytes UTF-8): the HMAC key of unsubscribe tokens. Required outside
  Development.
- `Crm:Unsubscribe:PreviousSigningKey` (*secret*, optional, at least 32 bytes when set): accepted for verification only. To
  rotate, move the current key here, put a new key in `SigningKey`, deploy both hosts, and remove `PreviousSigningKey` once the
  oldest email you still care about has aged out. Links signed with neither key stop working.
- `Crm:Unsubscribe:PublicBaseUrl`: the public https origin of the API (no query), for example `https://<api-host>`. Links are
  `<PublicBaseUrl>/u/<token>`. Outside Development it must be https on a real host (not localhost).

Other rules:

- **Postal address (CAN-SPAM).** An email campaign cannot be scheduled unless the rooftop has a `PostalAddress` tenant setting
  (rooftop row, else tenant row); scheduling answers 400, and a campaign whose address disappeared before sending is cancelled. The
  address and the unsubscribe link go in the footer of every commercial email: campaign (marketing) email and automatic
  sales-process (cadence) email steps alike. Saving or enabling an active sales process with an automatic email step answers 400
  unless the unsubscribe signing key is configured and every rooftop has a `PostalAddress`; a cadence email step that still
  finds either missing when it runs is skipped with a timeline note (`postal-address-missing` or `unsubscribe-key-missing`).
- **One-click unsubscribe (RFC 8058).** Marketing and automatic cadence email carry `List-Unsubscribe` and `List-Unsubscribe-Post:
  List-Unsubscribe=One-Click`; mail clients `POST /u/<token>`, which opts the address out without a page visit.
- **Link scanners.** `GET /u/<token>` also opts the address out immediately (no confirmation step). Security scanners that
  follow links in mail may therefore unsubscribe a recipient. This over-suppresses, which is legally safe; it is a known
  trade-off.
- Both routes answer a plain page, `200` for a valid token (also when the address no longer exists) and `400` for a bad one. They
  are not cached, not indexed and send no referrer; tokens are never logged.
- `Crm:Campaigns:BatchTimeBudget` (default `00:00:20`, at most 10 minutes): how long one run of the campaign job keeps sending
  before it stops and reschedules itself. Keep it well inside the scheduler lease (`Scheduler:LeaseDuration` minus
  `Scheduler:LeaseMargin`).

---

## 6. Job scheduler and reporting

### Scheduler

The Workers host runs the job scheduler (lead response SLA, lead reconcile, revocation auto-convert, sales-process steps, message
sends, appointment reminders, campaign batches). It claims jobs across tenants on its own login and runs each job's handler as the
job's tenant on the app login.

- `ConnectionStrings:Scheduler` (*secret*): the **dp_scheduler** login. It can only execute the claim, complete, release and
  fail procedures. Required outside Development: without it no job would ever run, so the host refuses to start.
- `Scheduler:MaxTransientAge` (default `00:15:00`, at most 1 day): how long after its due time a job keeps being retried after
  transient failures (deadlocks, timeouts) without counting attempts. After that, each failure counts; a job is given up after 10
  attempts with backoff. Each backoff moves the due time and opens a new window, so this is **not** a bound on duplicate sends:
  see the warning at the top of this guide for the real worst cases on the scheduler and consumer paths.
- `Scheduler:PollInterval` (`00:00:05`), `BatchSize` (50), `LeaseDuration` (`00:02:00`), `LeaseMargin` (`00:00:10`),
  `MinimumRunTime` (`00:00:10`): defaults in `appsettings.json`.

The app login (dp_app) cannot read `platform.ScheduledJob` at all; it schedules and cancels only through procedures that take the
tenant from the session.

### Reporting

- `ConnectionStrings:Reporting` (*secret*, optional): when set, dashboards read through it. It must use the **dp_app** login (row
  level security applies exactly as for `ConnectionStrings:App`); the API forces `ApplicationIntent=ReadOnly` on it, so an
  availability group listener routes it to a readable secondary. Unset: dashboards read through `ConnectionStrings:App`. Never
  point it at a more privileged login.

---

## 7. Tenant settings the CRM reads

Per tenant, optionally overridden per rooftop (`platform.TenantSetting`, rooftop row first):

| Key | Meaning | Default |
|---|---|---|
| `TimeZone` | Windows time zone id; required to send any message | none (set at onboarding) |
| `QuietHoursStart` / `QuietHoursEnd` | `HH:mm`, narrows 08:00 to 21:00 | `08:00` / `21:00` |
| `LeadResponseSlaMinutes` | first-response SLA | `15` |
| `AppointmentReminderHours` | reminder lead time, 1 to 720 | `24` |
| `AppointmentReminderTemplateId` | template for reminders | built-in text |
| `PostalAddress` | CAN-SPAM postal address for marketing and automatic cadence email | none (email campaigns and active processes with automatic email steps refused) |

---

## 8. Every setting

Environment variables use `__` for `:`. "Required" means required outside the Development and Test environments: the host refuses
to start without it, with a message that names the setting and never its value.

| Setting | Environment variable | Host | Required | Default | Notes |
|---|---|---|---|---|---|
| `ConnectionStrings:App` | `ConnectionStrings__App` | API, Workers | yes (every environment) | none | *secret*; dp_app |
| `ConnectionStrings:Identity` | `ConnectionStrings__Identity` | API | yes (every environment) | none | *secret*; dp_identity |
| `ConnectionStrings:Platform` | `ConnectionStrings__Platform` | API | yes (every environment) | none | *secret*; dp_platform |
| `ConnectionStrings:Relay` | `ConnectionStrings__Relay` | Workers | yes (every environment) | none | *secret*; dp_relay |
| `ConnectionStrings:Scheduler` | `ConnectionStrings__Scheduler` | Workers | yes | none | *secret*; dp_scheduler |
| `ConnectionStrings:Reporting` | `ConnectionStrings__Reporting` | API | no | falls back to `App` | *secret*; dp_app, read-only intent forced |
| `Redis:ConnectionString` | `Redis__ConnectionString` | API, Workers | yes | `localhost:6379` (refused outside Development) | *secret* when it carries a password |
| `Redis:Environment` | `Redis__Environment` | API, Workers | yes, not `dev` | `dev` | key prefix `dp:{env}:`; must match between API and Workers |
| `RabbitMq:Uri` | `RabbitMq__Uri` | Workers | yes, `amqp://` or `amqps://` | none | *secret*; the API never talks to the broker (it writes the outbox) |
| `Account:PasswordResetUrl` | `Account__PasswordResetUrl` | API | yes, https, not localhost | `https://localhost/reset-password` | |
| `Account:InviteUrl` | `Account__InviteUrl` | API | yes, https, not localhost | `https://localhost/accept-invite` | |
| `Security:Kek:*` | `Security__Kek__Provider`, ... | API | yes (a provider) | none | see [azure-key-vault.md](azure-key-vault.md) |
| `Crm:Webhooks:SigningKey` | `Crm__Webhooks__SigningKey` | API only | yes (Development and Test exempt); at least 32 bytes wherever set | none | *secret*; signs email and SMS webhooks |
| `Crm:Unsubscribe:SigningKey` | `Crm__Unsubscribe__SigningKey` | API, Workers | yes; at least 32 bytes wherever set | none | *secret* |
| `Crm:Unsubscribe:PreviousSigningKey` | `Crm__Unsubscribe__PreviousSigningKey` | API, Workers | no; at least 32 bytes when set | none | *secret*; rotation only |
| `Crm:Unsubscribe:PublicBaseUrl` | `Crm__Unsubscribe__PublicBaseUrl` | API, Workers | yes, https, not localhost | `https://localhost` in `appsettings.Development.json` only | |
| `Crm:Campaigns:BatchTimeBudget` | `Crm__Campaigns__BatchTimeBudget` | Workers | no | `00:00:20` | at most 10 minutes |
| `Crm:Sms:Provider` | `Crm__Sms__Provider` | API, Workers | no | `Logging` | only `Logging` is accepted |
| `Crm:Email:Provider` | `Crm__Email__Provider` | API, Workers | no | `Logging` | only `Logging` is accepted |
| `Scheduler:MaxTransientAge` | `Scheduler__MaxTransientAge` | Workers | no | `00:15:00` | at most 1 day |
| `Scheduler:PollInterval`, `BatchSize`, `LeaseDuration`, `LeaseMargin`, `MinimumRunTime` | `Scheduler__PollInterval`, ... | Workers | no | `00:00:05`, `50`, `00:02:00`, `00:00:10`, `00:00:10` | |
| `Consumers:MaxTransientAge` | `Consumers__MaxTransientAge` | Workers | no | `1.00:00:00` (24 h) | a message failing transiently is retried (first retry queue, no retry used) until its first transient failure is this old, then parked |
| `Consumers:RetryDelays` | `Consumers__RetryDelays__0`, `__1`, ... | Workers | no | `00:00:05`, `00:00:30`, `00:05:00` | one entry per counted retry before parking. **Configured entries are appended to these three defaults, not substituted** (.NET configuration binding of the list) |
| `Consumers:Prefetch` | `Consumers__Prefetch` | Workers | no | `16` | unacknowledged messages per consumer channel |
| `Consumers:RepublishConfirmTimeout` | `Consumers__RepublishConfirmTimeout` | Workers | no | `00:00:05` | wait for the broker to confirm a retry or parking copy; on timeout the consumer restarts |
| `OutboxRelay:BatchSize`, `PollInterval` | `OutboxRelay__BatchSize`, ... | Workers | no | `100`, `00:00:01` | |

The forwarded-headers settings (`Hosting:KnownProxies`, `Hosting:KnownNetworks`) and `Realtime:AllowedOrigins` are platform
settings, not CRM ones, but the per-IP limits above depend on them: behind a reverse proxy, configure the proxy as known so the
client IP is the caller's, not the proxy's.
