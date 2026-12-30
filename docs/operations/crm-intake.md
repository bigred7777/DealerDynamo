# CRM intake, messaging and campaigns: operator guide

This guide is for the operator who deploys DealerPlatform's CRM module (Plans 3 and 4). It covers connecting lead providers (ADF over
HTTP and by email), real SMS and email delivery through Twilio and SendGrid (provider webhooks, onboarding, entitlements and allowances,
the go-live checklist: section 3A), consent and quiet hours, marketing campaigns and unsubscribe links, the job scheduler and reporting. It
ends with every setting the CRM needs, in one table (section 8), and what the two processes check when they start (section 9).

> The repository is public. Never commit a signing key, connection string, vault name, tenant id, token or provider credential.
> Every value marked *secret* below comes from the environment (App Service / Container Apps settings, Key Vault references,
> pipeline variables) or from user secrets on a developer machine. The examples use placeholders such as `<token>` and
> `<your-mail-domain>`.

---

## How a message is sent (two phases)

Texts go out through Twilio and email through SendGrid (Plan 4), on the provider connection each dealer group was onboarded with (section
3A). Which provider a send uses comes from the connection table, never from configuration; a tenant with no live connection for a channel
sends nothing (`no-connection`, `channel-not-live`). The `Logging` providers remain for Development and Test, and for the host-wide kill
switch `Crm:Messaging:ForceLogging` (section 8), which sends everything to the log instead of a customer.

Every send, on the consumer path (`crm-messages`), the scheduler path (`crm.message.send`) and for system texts (STOP/HELP confirmations,
`crm-system-sms`), is **at most once from the customer's point of view**:

1. **Claim.** In its own short transaction the message moves from `Queued` to `Sending`, with `SendingStartedAt`, `SendAttempt` and a lease
   (`Crm:Sending:LeaseDuration`, 5 minutes). The checks run here: consent, quiet hours, the channel gate (Plan 5: the tenant's status
   first, read uncached, `tenant-inactive` unless Trial or Active, never for STOP/HELP confirmations; then entitlement, dealer switch,
   onboarding Live) and the allowance. A message the gate refuses is `Failed` or deferred with its reason and never reaches a provider.
2. **Call the provider**, outside any database transaction. Our message id travels with the send (Twilio: in the status callback URL;
   SendGrid: `custom_args.dp_message_id`), so callbacks match the message. Neither provider is assumed to de-duplicate, and each send uses a
   fresh connection (`Connection: close`). The provider is never called with less than its send timeout plus 5 s (15 s) left on the lease:
   such a claim is requeued (`lease-expired-before-send`) without a call. `Crm:Sending:LeaseDuration` and `LookupGrace` are therefore at
   least a minute each.
3. **Record the outcome** in a second transaction: `Sent` with the provider's message id, or `Failed` with a classified reason. A
   *transient* failure (timeout before the request left, 429, 5xx) requeues the message (at most `Crm:Sending:MaxAttempts`, 3, claims;
   a failure before any provider call, such as an unreadable connection secret or route key, or an expired lease, does not count);
   a *permanent* one (invalid number, landline, Twilio 21610 "recipient opted out", which also records a CRM opt-out) fails it.
4. **Reaper** (`crm.message.reap`). A message still `Sending` after its lease has an unknown outcome (the process died, or the provider
   accepted the call and the commit failed). A status callback settles it if one arrived; otherwise Twilio's message list is searched
   (same To and From, the body's hash, a window from 5 minutes before `SendingStartedAt`): exactly one match → `Sent` (unless that provider
   id is already another message's: then unknown); a status callback that arrives while the reaper looks still wins (`Sent`); clearly none once
   `Crm:Sending:LookupGrace` (10 minutes) has passed → `Queued` again; anything ambiguous → unknown. SendGrid has no reliable lookup, so an
   email still unresolved after the grace is unknown. **An unknown outcome is never resent automatically:** the message is `Failed`
   (`send-outcome-unknown`) with a timeline note, and staff decide.

Every SMS carries Twilio's `ValidityPeriod`: the seconds left before the recipient's quiet hours begin (section 4, strictest zone; at most
36 000 s). With less than 60 s left the claim defers the message instead, so a text Twilio queues behind a campaign's throughput expires
rather than arriving at night. System texts (STOP/HELP confirmations) carry no `ValidityPeriod`, by design: they answer the customer and
bypass quiet hours. Sent messages are metered for the allowance in the outcome transaction (SMS in segments, email one per
message; section 3A).

---

## 1. Lead intake: ADF/XML over HTTP

Providers that post ADF/XML directly use one URL per rooftop:

```
POST https://<api-host>/intake/adf/<token>
Content-Type: application/xml        (or text/xml)
```

### Tokens: issuing and rotating

- A token is **64 lower-case hexadecimal characters** (32 random bytes) generated by the platform. It is a bearer secret:
  whoever holds it can post leads to that rooftop. Send it to the provider over a secure channel; never put it in a ticket or a
  chat log. (Tokens issued before this change are 32 hexadecimal characters chosen by the operator; they keep working until
  retired.)
- Tokens are inbound addresses of kind `Webhook` with purpose `leads`. Only the platform assigns them (dp_app cannot). A platform
  operator issues one from the operator console, without an address (a caller-supplied `address` is refused with 400):

  ```
  POST /ops/tenants/<tenantId>/inbound-addresses
  { "rooftopId": "<rooftopId>", "kind": "Webhook", "purpose": "leads" }
  ```

  The answer is `201 {"id": "<inboundAddressId>", "token": "<token>"}`. The token is shown **only in this response**: copy it
  to the provider at once; if it is lost, issue a new one and retire the old one. Email and Sms addresses are still chosen by the
  operator (`"address"` required) and the answer carries no token.

  The call is audited in the tenant (`Ops:AssignInboundAddress`); for a Webhook address the audit row keeps only
  `sha256:<first 12 hex digits of the token's SHA-256>`, never the token. An address that is already active anywhere is refused
  (409).
- **Rotation:** issue a new token for the rooftop, give the provider the new URL, and once the provider has switched, retire the old
  one. Retiring is the procedure `integration.usp_RetireInboundAddress @InboundAddressId = <id>`, run on the platform login
  (dp_platform) with the tenant in `SESSION_CONTEXT` (there is no console endpoint for it yet). A retired token answers 404 at once,
  and the same value can be assigned again later.

### Limits and responses

Checks run in this order:

| Check | Answer |
|---|---|
| More than 300 requests a minute from one client IP (an IPv6 client counts by its /64) | `429` with `Retry-After` |
| Token not 64 (or, for an older token, 32) lower-case hex, or not an active `Webhook` address | `404` |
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

### Held leads: suspended and closed dealers (Plan 5)

The tenant's status (`platform.Tenant.Status`, read uncached) decides what intake does with a parsed lead. The full staff view, including
replies and campaigns, is in the [staff guide](admin-console.md).

- **Trial or Active:** processed as above.
- **Suspended:** the raw payload is stored with `ProcessingStatus = Held`, its parsed lead kept, and nothing is enqueued and no reconcile job
  is scheduled. The provider gets its usual answer (`202`), and a resend is still `200 duplicate`. The lead reconciler ignores held rows, so
  they raise no retries and no "lead stuck" alarm. A lead already in the `crm-leads` queue when the tenant is suspended is moved to `Held`
  by the consumer instead of being processed. An inbound text or email from an unknown sender (section 4) is held the same way, with the
  message as its payload.
- **Closed:** nothing is stored. ADF answers the same `404` as an unknown token, and lead email the same empty `202` as an unknown recipient
  (counted in `dp.crm.intake.email_unrouted` with `reason=closed`). A lead already in the `crm-leads` queue when the tenant is closed is set
  to `Rejected` (`tenant-closed`) by the consumer, never `Held`, so a Closed tenant gains no held rows.

**The release job** (`crm.lead.release_held`, refId = the tenant id). Changing a tenant's status to Trial or Active
(`POST /ops/tenants/{id}/status`) schedules it, due at once, in the same transaction as the change. Each run takes the tenant's oldest 200
held rows (by `ReceivedAt`, then `Id`), moves them back to `Received`, enqueues `crm.lead.received` and schedules a reconcile job for each,
in that order, and runs again at once while more remain (the read uses the filtered index `IX_LeadRawPayload_Held`: the query states the
status as the literal `N'Held'`, never a parameter, because SQL Server matches a filtered index only to the same literal). It does nothing (and
does not reschedule) if the tenant is not Trial or Active when it runs. Each released row gets `ReleasedAt` = the release time: lead
processing copies it to `crm.Lead.ReleasedAt` and starts the lead's **first-response clock there** (the `crm.lead.first_response_due` job is
due at release + `LeadResponseSlaMinutes`, and the dashboard's response time is measured from it), while `Lead.ReceivedAt` stays the true
arrival. A held message from an unknown sender becomes a lead with the message in its conversation, timed at its arrival; two consumers
releasing two held messages of one new sender take the sender's contact-point lock, so they make one customer. A held row
whose parsed lead cannot be read is set to `Rejected` (`unreadable-parsed-json`, payload kept for reprocessing) so the job always
progresses. Leads held for a tenant that is later Closed are never released. Intake, the consumer and the job take a shared lock on the
tenant row first, so a status change waits for leads in flight and no lead is held after a reactivation it would miss.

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

## 3. Generic signed SMS webhooks (the Logging/test provider)

These endpoints remain for the Logging provider, tests and any adapter in front of another provider. **Twilio does not use them**: it
posts to its own route-keyed webhooks (section 3A). Configure such an adapter to post JSON to:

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

On a local stack started with `aspire run`, the AppHost generates this key on the first run (the parameter `webhook-signing-key`,
kept in the Aspire secrets file with the other generated keys) and passes it to the API, so signed webhooks can be tried locally;
`aspire secret get Parameters:webhook-signing-key` from the repository root reads it. The end-to-end suite uses it to post a made-up
inbound text.

**Rotating the webhook key.** `Crm:Webhooks:PreviousSigningKey` (*secret*, optional, at least 32 bytes when set) is accepted for
verification only, compared in constant time like the current key. To rotate: put the new key in `SigningKey` and the old one in
`PreviousSigningKey` on the API, deploy, switch the relay to the new key, then remove `PreviousSigningKey`. A signature made with
any other key is still 401. The signature covers only the body (and the recipient for email): there is no signed timestamp on these
generic endpoints, so a captured request can be replayed until its provider id is seen again. The provider webhooks of section 3A are
not affected (SendGrid's signature covers a timestamp checked to 5 minutes; Twilio callbacks are idempotent on their message SID).

---

## 3A. Real SMS and email delivery: Twilio and SendGrid (Plan 4)

DealerDynamo operates the provider accounts for its dealers: one Twilio parent (ISV) account with a **subaccount per dealer group**, and one
SendGrid parent account with a **subuser per dealer group**, so one dealer's traffic, complaints or suspension never touch another's. Staff
(operators) onboard each group step by step through `/ops/tenants/{tenantId}/onboarding/...`; nothing is sent on a channel until its track is
Live **and** the rooftop's contract includes it (entitlement) **and** the dealer's switch is on **and** (Plan 5) the tenant is Trial or
Active. Plan 5 adds a second mode per channel, the dealer's **own** Twilio or SendGrid account: the subaccount, subuser, brand, campaign,
messaging-service, number and subdomain steps below are refused (`account-mode-dealer-owned`) in that mode, and the dealer's existing objects
are connected instead. The mode is decided by the channel's connections (a non-disabled dealer-owned connection makes it dealer-owned, other
non-disabled connections make it managed); only while the channel has no connection does the entitlement (`sms.dealerOwnedAccount`,
`email.dealerOwnedAccount`) decide, so the entitlement in effect permits creating a dealer-owned connection. See the
[staff guide](admin-console.md), section 6.

| Level | Twilio | SendGrid |
|---|---|---|
| Dealer group (tenant) | 1 subaccount (an Active Twilio connection holding its auth token, encrypted) | 1 subuser (an Active SendGrid connection holding its `mail.send` key, encrypted); 1 subdomain `{tenantSlug}.{Email:SharedParentDomain}` |
| Brand unit (the group, or a rooftop with its own EIN) | 1 Trust Hub secondary customer profile, 1 A2P brand, **1 campaign and 1 messaging service** | (none) |
| Rooftop | its number(s), in its brand unit's messaging service | its From address `{rooftopSlug}@{tenantSlug}.{parent}` (or on the dealer's own domain) |

Provider secrets live only in `integration.ProviderConnectionSecret` (envelope-encrypted under the tenant's data key, which the KEK wraps;
never returned by an API, never audited or logged). Both hosts decrypt them (webhook verification in the API, sends in the Workers), so both
need the KEK settings (`Security:Kek:*`, section 8). Platform credentials (the Twilio parent account, the SendGrid parent key, Azure DNS)
come from Key Vault or the environment only.

### Provider webhooks (route keys)

Each connection has a random 128-bit **route key** (stored hashed; shown once, when an operator creates a connection by hand). Provisioning
points the provider at it:

```
POST https://<api-host>/webhooks/twilio/<routeKey>/status?m=<messageId>   Twilio status callbacks (set per message)
POST https://<api-host>/webhooks/twilio/<routeKey>/sms                    Twilio inbound texts (on the messaging service)
POST https://<api-host>/webhooks/sendgrid/<routeKey>/events               SendGrid signed event webhook (on the subuser)
```

- Every Twilio URL also carries Twilio's connection overrides as its fragment, `#rc=5&rp=5xx,ct,rt` (retry up to 5 times on a 5xx, a
  connect timeout or a read timeout; by default Twilio does not retry a 5xx). Twilio leaves the fragment out of the request and of the
  signed URL, so verification is unchanged.
- `<api-host>` is `Webhooks:PublicBaseUrl`, set identically on the API and the Workers (the Workers build the status callback URLs). Twilio
  signs the exact URL it was given, so signatures are verified against this setting, **never** against forwarded headers. Outside
  Development and Test both hosts refuse to start when it is set to anything but an https origin on a real host (not http, not
  `localhost`, not a loopback address). It is optional at startup and required lazily: the first Twilio send or webhook without it fails.
- **Twilio:** `X-Twilio-Signature` (HMAC-SHA1 over URL + sorted form fields) with the subaccount's auth token; the token retired by a
  rotation still verifies for 24 hours. **SendGrid:** the ECDSA signature over the timestamp and the raw body, with the subuser's event
  webhook public key (in the connection's config; the previous key verifies for 24 hours after a change); a timestamp outside 5 minutes is
  refused, so a captured callback cannot be replayed.
- An unknown or malformed key, a wrong provider or a bad signature answers **404** (never 401), and counts toward the client IP's
  failure-only bucket (120 a minute, shared with section 3). Failures on a key that resolves count against that key, and never block a
  request that verifies.
- A route key replaced by a re-run of `messaging-service` or `subdomain` keeps resolving for `Webhooks:RetiredRouteKeyGrace` (7 days by
  default, at most 90), so late receipts still arrive.
- **`webhook-promote-pending`.** When the provider already has the new URL but our database could not make its key the active one (a
  deadlock, a timeout), the step keeps its status (a Done step stays Done) with `LastError` `webhook-promote-pending`. The reconciler reads
  the provider's URL back and promotes the key it carries (or clears the marker with `webhook-update-failed` when the provider has another
  URL); the next re-run of the action does the same before it issues a new key. Nothing to do by hand, unless it stays pending.
- The legacy unsigned `POST /webhooks/sms/status` (section 3) only ever changes messages sent with no provider connection (the Logging
  provider); a Twilio or SendGrid message is updated only through its signed, route-keyed webhook.
- **Route keys and tokens never reach the logs.** ASP.NET Core's request log (`Microsoft.AspNetCore.Hosting.Diagnostics`, which also scopes
  the raw path into every line of a request) and the route matcher's Debug lines are turned off in code whatever the configuration says. The
  API writes its own request log instead (category `DealerPlatform.Api.Hosting.RequestLoggingMiddleware`, Information): `HTTP POST
  /webhooks/twilio/{redacted}/status responded 200 in 12 ms`. The route key, the ADF intake token (`/intake/adf/{redacted}`) and the
  unsubscribe token (`/u/{redacted}`) are replaced; the query string is never logged.

What the callbacks do:

| Callback | Effect |
|---|---|
| Twilio status `accepted`/`queued`/`sending`/`sent` | `Sent` |
| Twilio status `delivered` | `Delivered` |
| Twilio status `undelivered`/`failed` | `Failed`, with Twilio's error code on `ProviderFailureCode` (21610 also records a CRM opt-out, source `provider-optout`) |
| Twilio inbound text | as an inbound SMS in section 4: the rooftop from `To` (its crm number), the opt-out detector, STOP/START/HELP. Answered with empty TwiML (`<Response/>`): the CRM sends its own replies |
| SendGrid `processed`, `deferred` | `Sent` (deferred changes nothing) |
| SendGrid `delivered` | `Delivered` |
| SendGrid `bounce`, `type: bounce` (hard bounce) | `Failed` (`bounce`), and the address is marked **undeliverable** (below); after `Delivered` the message stays `Delivered` with a timeline note, and the address is still marked |
| SendGrid `bounce`, `type: blocked` | `Failed` (`blocked`); the address is not marked |
| SendGrid `bounce` without a `type` | `Failed` (`bounce`); not proven hard, so the address is not marked |
| SendGrid `dropped` | `Failed` with a slug of SendGrid's reason (`dropped-unsubscribed-address`...) |
| SendGrid `unsubscribe`, `group_unsubscribe` | email `OptOut` (source `provider-unsubscribe`), marketing paused |
| SendGrid `spamreport` | email `OptOut` (source `provider-spam`), marketing paused; never cleared |

**Suppression sync.** When the CRM records a new *Written* email opt-in for an address, the Workers (`crm-email-suppression`) remove it from
the subuser's global-unsubscribe and bounce lists (with `SendGrid:ParentApiKey`, `on-behalf-of` the subuser). A spam report is never removed:
that address stays `Failed (dropped)` at SendGrid.

**Undeliverable email addresses (user decision 5).** A hard bounce sets `crm.CustomerEmail.UndeliverableAt` (the event's time) and
`UndeliverableReason = hard-bounce` on every live email contact point of that tenant with the message's To address (several customers
sharing it are all marked; other tenants never are). `blocked`, `deferred` and `dropped` never mark an address. A redelivered bounce changes
nothing (the event receipt), and an already marked address keeps its first time. The customer API shows `undeliverableAt` and
`undeliverableReason` on each email.

- **Effect.** Any email to a marked address of that customer, whatever its purpose (conversational included: SendGrid would drop it), is
  refused at queue (a campaign records the recipient `Skipped` with `email-undeliverable`) and, if already queued, fails at claim with
  `email-undeliverable` and a timeline note, before any provider call. Both places check it after consent's refusal (a recipient who is
  also opted out is reported `email-opted-out`) and before the quiet-hours deferral (an automated email fails at once instead of waiting
  for the next window).
- **Clearing.** (1) The contact point's address changes. (2) Staff clear it: `DELETE /api/customers/{id}/emails/{emailId}/undeliverable`
  (`customer.write`). It clears **every** live email point of the tenant with that address (the scope a bounce marks), writes one audit
  row `Email:UndeliverableCleared` per point (customer id, requested point id, previous reason code; never the address), and, after commit,
  the Workers (`crm-email-bounce-clear`) remove the address from the subuser's **bounce** list only (`DELETE /v3/suppression/bounces/{email}`,
  `on-behalf-of` the subuser). Unsubscribes and spam reports are never touched, so a customer's own unsubscribe stands. A tenant without a
  SendGrid connection (Logging provider) is skipped; a 404 counts as done and a failure is retried; it is skipped when the address has
  been marked again since. Like the other contact-point DELETE routes it takes no If-Match; a concurrent change of a point answers 409;
  clearing a clear address is 204 with nothing written. (3) A dealer *Written* email opt-in for the address: in the same transaction as
  the consent row it clears every matching point of the tenant, and the suppression sync above lifts SendGrid's unsubscribe and bounce
  suppressions.
- **Logs** carry the message id, the number of points marked and reason codes only, never the address.

### Onboarding runbook

All calls are operator calls (a full operator session, never impersonating; every write audited with your reason). Actions are idempotent
commands: re-running one looks objects up at the provider before creating anything, so an action that timed out (502
`provider-outcome-unknown`) is simply run again. Answers: 200 with the step, 409 `onboarding-out-of-order` (with `blockingStep`), 409
`provisioning-failed` / `provisioning-busy` (with `reasonCode`), 422 (the provider refused: `reasonCode` `twilio-<code>`), 503 when a platform
setting is missing (`twilio-parent-not-configured`, `sendgrid-ips-not-configured`, `email-domain-not-configured`, `dns-not-configured`) or the
provider is down. `GET /ops/tenants/{id}/onboarding` shows every track, unit and step with its status and ETag. Steps waiting on the provider
(`WaitingOnProvider`) are advanced only by the reconciler job (`crm.onboarding.reconcile`, every 15 minutes per tenant while any step
waits; `Crm:Onboarding:ReconcileBatchSize` steps a run, at most about 60 s of polling, then it continues a minute later). Calling
`business-profile`, `brand` or `campaign` again while its step waits does not poll Twilio: it answers the stored state and reschedules the
reconciler (so a reconciler job that had given up is revived). One step's failure never stops the run: each step is polled with its own
timeout and the job always reschedules while anything waits. A rejection (Twilio, TCR) sets `ActionRequired` with the provider's reason
code (never its text): correct the data and run the action again.

**The generic step endpoint** (`POST /onboarding/{track}/{step}`, `{rooftopId?, status, note?, reason}`) sets any status only on the manual
steps: `sms-brand/carrier-optout`, `sms-rooftop/live` and `email-group/live`. A step a provisioning action owns (every other step) may only
be corrected to `InProgress` or `ActionRequired` there (409 `onboarding-step-provisioned` otherwise) and takes no `providerRef` (400): run its
action to complete it.

**Prerequisites and remedies:**

- The parent account's **primary customer profile** (`Twilio:Parent:PrimaryCustomerProfileSid`, approved in Trust Hub) must exist before
  any `business-profile`: every secondary profile is assigned to it.
- Moving a rooftop from the group's brand to **its own EIN** gives it a second number on its own messaging service: raise its
  `sms.numbersPerRooftop` first, or `number` answers `numbers-per-rooftop-exceeded`.
- A **Disabled connection** is brought back with `POST /ops/tenants/{id}/connections/{connectionId}/status` (`Active`), never by re-running
  `subaccount` or `subuser` (they would make a new one).
- **`number-already-assigned`** (the bought number is already another rooftop's crm inbound address): the step is `ActionRequired` and nothing
  was created. Release or reassign that inbound address (or release the number at Twilio), then run `number` again; it reuses the number
  already bought under the same name.
- A rooftop whose **own connection is AuthFailed** is blocked (`connection-auth-failed`); it never falls back to the group's connection (the
  group's brand). Fix its credentials (`PUT .../connections/{id}/secret`), or disable it to send through the group's.

**Before either track:** grant the contract (`POST /ops/tenants/{id}/entitlements`, body `{rooftopId?, key, value, effectiveFrom,
effectiveTo?, contractRef, reason}`): `sms.included` / `email.included` = `true`, and the allowances (below). Set the rooftop's `TimeZone`
(`PUT /ops/tenants/{id}/settings/TimeZone`) and, for email, its `PostalAddress`.

#### SMS track

| # | Call | Notes |
|---|---|---|
| 1 | `PUT /onboarding/business-profile` `{rooftopId?, legalName, ein, address{street, city, state, postalCode}, contact{firstName, lastName, email, phone}, website?}` | The brand unit's Trust Hub data. A `rooftopId` makes that rooftop a separate-EIN brand unit. The EIN, address and contact are stored encrypted and never logged or audited. If-Match once a profile exists |
| 2 | `POST /onboarding/sms/subaccount` `{}` | The group's subaccount and its Active Twilio connection (its token stored as the connection secret) |
| 3 | `POST /onboarding/sms/business-profile` `{rooftopId?}` | Submits the secondary customer profile (assigned to `Twilio:Parent:PrimaryCustomerProfileSid` when set). WaitingOnProvider until Twilio approves |
| 4 | `POST /onboarding/sms/brand` `{rooftopId?, companyType?, stockExchange?, stockTicker?}` | The A2P brand. Public companies wait for Authentication+ (an email to the brand contact) |
| 5 | `GET /onboarding/sms/campaign-text?rooftopId=` then `POST /onboarding/sms/campaign` `{rooftopId?, useCase, sampleMessages[], optInDescription?}` | One campaign per brand unit. Samples must name the brand; the opt-in text describes **the dealer's own consent capture only** (it includes the third-party flow only while that override is in force, below) |
| 6 | `POST /onboarding/sms/messaging-service` `{rooftopId?}` | The messaging service, with its inbound and status URLs on the connection's route key. A re-run issues a new key and switches only after Twilio confirms; if Twilio refuses, the step stays Done with `LastError` `webhook-update-failed`: **run it again within `Webhooks:RetiredRouteKeyGrace`** (7 days), or texts and STOP callbacks routed to the staged key stop resolving |
| 7 | `POST /onboarding/sms-brand/carrier-optout` `{rooftopId?, status: "Done", reason}` | Manual: Done only once **either** Twilio Support confirmed the subaccount's default STOP handling is disabled, **or** Twilio keeps its handling and the unit's connection has `providerHandlesStopReply: true` (below) |
| 8 | `POST /onboarding/sms/number` `{rooftopId, areaCode?}` | Buys a number, puts it in the unit's messaging service sender pool, and creates its sender and its crm inbound address in one transaction. `sms.numbersPerRooftop` caps it |
| 9 | `POST /onboarding/sms/test-send` `{rooftopId, to}` | `to` must be a customer of the tenant with an SMS opt-in. Exactly this message passes the gate before Live; the Workers send it; Twilio's `delivered` callback, then the reconciler, mark the step Done. Run again on a Done step (a live rooftop), it sends a new test text through the normal path and **never takes the step out of Done**: its `LastError` reads `test-send-pending`, then clears when delivered or becomes `test-send-failed[:code]` |
| 10 | `POST /onboarding/sms-rooftop/live` `{rooftopId, status: "Done", reason}` | The rooftop sends from now on |

Points to know:

- **A rooftop subaccount moves that rooftop's sending off the group at once.** `subaccount` with a `rooftopId` creates an Active Twilio
  connection for the rooftop (on its own subaccount with `sms.separateSubaccount`, otherwise on the group's). The sending gate prefers a
  rooftop's Active connection, so from that moment the rooftop sends only from numbers on *that* connection: until the rooftop's own brand unit
  is live and it has a number there, its texts are refused (`no-connection`). Do it only for a rooftop that is being registered under its own
  EIN. To undo it, disable the rooftop connection; the brand-unit revert (`POST /onboarding/sms-brand/{rooftopId}/revert`) refuses
  (`provider-objects-exist`) while one is not Disabled.
- **A non-separate rooftop connection holds a copy of the group's subaccount token.** It is copied when the rooftop connection is created.
  After rotating the group subaccount's auth token at Twilio, put the new token on the group connection **and** on every rooftop Twilio
  connection with the same `subaccountSid` (`PUT /ops/tenants/{id}/connections/{connectionId}/secret`). A stale copy fails webhook signature
  checks for that rooftop and marks the connection AuthFailed on its next provisioning call.
- **Campaign throughput (Plan 4 Task 14).** Each brand unit's SMS campaigns are paced to its 10DLC campaign's throughput, stored on the unit's
  `SmsBrand/campaign` step as `throughputPerMinute`. The reconciler, and the `campaign` action when it finds a campaign already VERIFIED, store
  Twilio's MPS × 60 when Twilio reports one. Until a value is stored the unit paces at **60 per minute**. Set or correct it with
  `PUT /ops/tenants/{id}/onboarding/sms/campaign/throughput`, body `{rooftopId?, throughputPerMinute, reason?}` (1 to 6000; If-Match = the
  campaign step's ETag from the onboarding GET). An operator's value wins: Twilio's never replaces it.
- `Crm:Onboarding:ReconcileBatchSize` (Workers; 1 to 100, default 10): the most waiting steps one reconciler run polls per tenant. A bad
  value stops the Workers at startup, naming the setting.

#### Email track

| # | Call | Notes |
|---|---|---|
| 1 | `POST /onboarding/email/subuser` `{}` | The group's subuser (`dd{tenantId:N}`, the parent's `SendGrid:Ips` assigned), its `mail.send` key, and its Active SendGrid connection |
| 2 | `POST /onboarding/email/subdomain` `{}` | Authenticates `{tenantSlug}.{Email:SharedParentDomain}` in the subuser and writes its CNAMEs to the Azure DNS zone (validated at once when DNS has propagated, else WaitingOnProvider for the reconciler), configures the **signed** event webhook on the route key, and creates each rooftop's From address |
| 3 | `POST /onboarding/email/test-send` `{rooftopId, to}` | `to` must be a customer; the rooftop needs its crm inbound email address (the Reply-To). SendGrid's `delivered` event, then the reconciler, mark the step Done. The step is the **group's**: run again once Done, it sends a new test email and never takes email down for the group (`LastError` `test-send-pending`, then cleared or `test-send-failed`) |
| 4 | `POST /onboarding/email-group/live` `{status: "Done", reason}` | The group sends on its subdomain from now on |
| opt. | `POST /onboarding/email/own-domain` `{rooftopId?, domain}`, then `POST /onboarding/email/own-domain/verify` `{rooftopId?}` | The dealer's own domain, per group or per rooftop, only after `subdomain` is Done. Returns the CNAMEs for the dealer to publish (nothing is written to our zone); `verify` validates them, then requires the dealer's `_dmarc.{domain}` TXT record with `v=DMARC1` and a `p=` policy (409 `dmarc-missing`; 503 `dmarc-lookup-unavailable` when DNS does not answer) and moves the From address(es). The subdomain stays as fallback. DMARC is checked on the exact domain: an organisational-domain policy alone is not accepted. Re-running `verify` on a verified domain never demotes it: a SendGrid blip, a DMARC timeout or a missing record is only the step's `LastError` (set the step back with the step endpoint to take it down). From addresses move to an own domain only once its whole track is Done |

Points to know:

- **Slugs are permanent.** The group's subdomain is `{tenantSlug}.{Email:SharedParentDomain}` and each rooftop sends from
  `{rooftopSlug}@...`. Slugs are derived from the names at first use, stored (`integration.MessagingSlug`) and never changed: renaming a tenant
  or rooftop does not move its addresses or DNS names. Collisions and reserved names (`www`, `mail`, `api`, `em123`, `s1`...) get a numeric
  suffix.
- **Only the tenant's own names are written to the zone.** A SendGrid record outside `{tenantSlug}.{parent}` (another dealer's name, the
  parent, the apex) refuses the whole step (`dns-record-out-of-scope`) and nothing is written. `Email:SharedParentDomain` must be the Azure
  DNS zone or a subdomain of it (`dns-zone-mismatch` otherwise).
- **A rooftop added later** gets its From address from a `subdomain` re-run (the only supported way; it creates the missing senders and
  leaves the step Done); until then its email is refused with `email-sender-not-provisioned`.
- **`email.useOwnDomain`** is not a setting: whether a rooftop sends from an own domain is derived from onboarding (its own or the group's
  own-domain track Done).
- **Re-running `subdomain`** re-upserts the CNAMEs, re-configures the signed event webhook (a new route key, promoted only once SendGrid
  confirms the URL; a changed signing key keeps the previous one verifying for 24 h) and refreshes the From addresses. A failed webhook update
  leaves the step Done with `webhook-update-failed`: **run it again within `Webhooks:RetiredRouteKeyGrace`**.
- The display name of a From address is the rooftop's `email.senderDisplayName` (dealer setting), else the rooftop's name; Reply-To is the
  rooftop's crm inbound address, so replies reach the email intake (section 2).

### Twilio: disabling the default STOP handling (Support request)

The CRM is the source of truth for opt-outs: it detects STOP/START/HELP itself (section 4) and sends its own confirmation. Twilio's default
opt-out handling (and Advanced Opt-Out on a messaging service) would also reply and block. Whether it can be switched off for a 10DLC
subaccount by API is a spec 12 item; until confirmed, ask **Twilio Support** for each new subaccount:

> Please disable default opt-out keyword handling (STOP/START/HELP auto-replies and blocking) for subaccount `<subaccount SID>` under our
> ISV parent account `<parent SID>`; our application processes opt-out keywords and sends the confirmations. Please confirm when done.

Mark `sms-brand/carrier-optout` Done (with the ticket number as the reason) once Support confirms, **or**, if Twilio keeps its handling,
once the unit's connection has `providerHandlesStopReply: true` (so the CRM does not answer STOP twice). If Twilio keeps its handling on, STOP
still reaches the CRM (Twilio forwards the inbound text) and the CRM still records the opt-out. With `providerHandlesStopReply` false or
missing, the CRM always sends its own confirmation (`SystemSmsSender`); what Twilio then does is not confirmed yet (a spec 12 item, and
"Before go-live" in the [staff guide](admin-console.md)): either it delivers it (the customer gets two confirmations) or it refuses it with
21610, which is recorded on the system text as failed (`provider-optout (21610)`), never retried, and harmless. A connection whose
`ConfigJson` has `providerHandlesStopReply: true` suppresses the CRM's confirmation instead (recorded as `provider-handles-stop-reply`). Set it at creation, or later on any non-Disabled Twilio connection (platform- or dealer-owned) with
`POST /ops/tenants/{tenantId}/connections/{connectionId}/stop-reply` `{providerHandlesStopReply: true|false, reason}` (If-Match required; 204 with
the new ETag; audited `Ops:SetProviderHandlesStopReply` with the old and new value when it changes). The next STOP confirmation follows it.

### SendGrid: plan, IPs and subusers

- **Plan.** Subusers need a SendGrid plan that includes them (Pro or higher at the time of writing); the subuser cap of the plan must cover
  the expected number of dealer groups (spec 12: confirm the tier and cap before go-live).
- **IPs.** `SendGrid:Ips` lists the parent account's sending IPs; each new subuser is assigned all of them (shared IPs; dedicated IPs per
  dealer are deferred). Warm new IPs before volume.
- **Subuser notices.** Each subuser is created with the contact address `dd{tenantId:N}@{Email:SharedParentDomain}`. SendGrid sends account
  notices (suspensions, compliance reviews) there, so **route that mailbox**: a catch-all or MX for the parent domain that delivers
  `dd*@<parent>` to the operations mailbox.
- **Keys.** Each subuser's API key has `mail.send` only. Suppression removal and provisioning use the parent key (`SendGrid:ParentApiKey`)
  with `on-behalf-of`. Abandoned domain authentications (a re-run after a failed create) are not cleaned up automatically.

### DNS: delegating the shared parent domain

The shared sending domain (`Email:SharedParentDomain`, never in the repo) must be served by the Azure DNS zone `AzureDns:ZoneName` (the
domain itself, or a subdomain of the zone):

1. Create the Azure DNS zone (for example `mail.<your-domain>` as its own zone) in `AzureDns:SubscriptionId` / `AzureDns:ResourceGroup`.
2. At the registrar or the parent zone, add **NS** records for the shared domain pointing to the four Azure name servers of that zone
   (delegation), and wait for propagation (`dig NS <shared domain>` answers with the Azure servers).
3. Give the API's managed identity **DNS Zone Contributor** on that zone only (nothing else in the subscription).
4. Publish the parent's own records there: SPF/DMARC for the parent (`_dmarc.<shared domain>` with at least `p=none` and a reporting address)
   and the MX or catch-all for subuser notices.
5. The `subdomain` action then writes only `{tenantSlug}.<shared domain>` CNAMEs.

The API host must reach public DNS (UDP/TCP 53 to its resolvers): the DMARC check for dealers' own domains uses it (503
`dmarc-lookup-unavailable` otherwise).

### Allowances and entitlement keys

Entitlements are contract terms: effective-dated rows (`effectiveFrom`, `effectiveTo`), a contract reference and a reason, written only by
operators (`/ops/tenants/{id}/entitlements`; `.../{entitlementId}/end` ends one, never deletes). A rooftop row overrides the tenant row;
periods of the same key and level may not overlap. A dealer setting never exceeds its entitlement.

| Key | Type (default) | Effect |
|---|---|---|
| `sms.included`, `email.included` | bool (`false`) | The channel is in the contract. Effective channel = this **and** the dealer switch `sms.enabled` / `email.enabled` (default on) **and** onboarding Live |
| `sms.monthlyAllowance` | int (`0`) | SMS **segments** per rooftop per calendar month (rooftop's zone). `0` with the channel included = **unlimited**: a contract with a cap must set it; `0` is never a hard ceiling |
| `email.monthlyAllowance` | int (`0`) | Emails (one per message) per rooftop per month; `0` = **unlimited** (not a hard ceiling) |
| `sms.numbersPerRooftop` | int (`1`) | The most numbers the `number` action buys for a rooftop |
| `allowance.blockEssential` | bool (`false`) | At the allowance, also block Transactional and Conversational messages (abuse, non-payment). STOP/HELP texts are never blocked |
| `sms.separateSubaccount` | bool (`false`) | A separate-EIN rooftop gets its own Twilio subaccount instead of the group's |
| `sms.campaignPerRooftop` | bool (`false`) | Not supported yet: granting `true` is refused (409 `not-supported-yet`) |
| `sms.allowThirdPartyLeadConsent` | bool (`false`) | The narrow third-party consent override (below) |
| `sms.dealerOwnedAccount`, `email.dealerOwnedAccount` | bool (`false`) | Plan 5: permits a dealer-owned connection for the channel, and is the channel's mode while it has no connection (once it has one, the connection decides). Tenant level only (a rooftop grant is refused). A dealer-owned channel's allowance still meters and warns but never blocks. See the [staff guide](admin-console.md) |

At the allowance, `Automated` and `Marketing` sends are refused (`allowance-exceeded`; campaigns skip the recipient with that reason);
reminders, staff replies and STOP/HELP confirmations go on (unless `allowance.blockEssential`). A dealer-owned channel (by the rule above:
its connection, else the entitlement) is never refused at the allowance (Plan 5): the units are still counted and the warnings below still fire. Crossing 80% and 100% raises one realtime
alert (`crm.usage.threshold`) and one timeline/ops note each per period. Usage is in `crm.MessageUsage`.

**Raising an allowance mid-month re-arms its warnings.** A threshold that already alerted this period is re-armed when usage is back below
it under the new allowance: crossing the new 80% (or 100%) alerts again, once, and re-stamps `Alerted80At` / `Alerted100At`. Example: 80% of
10 alerted at 8 units; the allowance is raised to 1000; at 800 units the dealer gets a fresh 80% warning. A dealer still at or past a
threshold after the raise (9 of 10, raised to 11: 80% is 9) is not alerted again for it. Lowering an allowance below current usage alerts
any threshold not yet alerted this period on the next send. Unlimited allowances (`0`) never alert. If the allowance terms cannot be read
at the moment a send crosses a re-armed threshold (a malformed entitlement value), that crossing is not alerted: the units are still
counted, and the threshold is alerted on the next crossing with readable terms only if usage is again below it first.

Operator-tier settings (`PUT /ops/tenants/{id}/settings/{key}` with a reason): `CampaignAudienceScope`, `TimeZone`. Dealer settings (`PUT
/api/settings/{key}`): quiet hours (narrow only), `PostalAddress`, `email.senderDisplayName`, `sms.senderName` (HELP text),
`sms.campaignRatePerMinute` (throttles below the brand throughput only), `sms.enabled`, `email.enabled`. An operator may change any of
them through the ops PUT (always with a reason), and remove a store's own value with `DELETE /ops/tenants/{id}/settings/{key}?rooftopId=&reason=`
(If-Match of the store row; the store then follows the tenant value or the default). `GET /ops/tenants/{id}/lead-sources` lists the
dealer's live lead sources (at most 500, by name, with the total) for the allowlist below.

### Third-party lead consent override

By default `Automated` and `Marketing` texts need consent the dealer captured itself (`CapturedBy = Dealer`); consent that arrived with an ADF
lead is `ThirdPartyLead` and is refused (`sms-consent-third-party`), because carriers reject such campaigns. The override
`sms.allowThirdPartyLeadConsent` is defensible only for consent that **names that dealer**, never for shared or sold lists, and needs all of:

1. **Allowlist.** Only lead sources on `/ops/tenants/{id}/third-party-consent-sources` (`POST {leadSourceId, reason}`) count; any other
   source's consent stays ineligible. **Precondition: give each allowlisted provider its own intake token; never share a token between
   providers. The source name in a lead is asserted by the sender.**
2. **Proof per contact.** The disclosure text the consumer saw (from the ADF's structured `<consent>` element, never a comments line), a
   timestamp, and an IP address or a consent-certificate reference (`crm.ConsentEvidence`). Proof is recorded **only for leads that arrived
   on the tokened ADF HTTP route** (`/intake/adf/{token}`); an email-ADF's consent is kept without proof. Without it the consent stays
   ineligible. Such strong consent also replaces a dealer opt-in that is not Written with evidence (Verbal, InboundInitiated, or Written
   without an `EvidenceRef`) as the number's latest row; a dealer opt-in that is Written with evidence is never displaced, and weak
   consent displaces no dealer opt-in (section 4, "Consent bases").
3. **A truthful campaign.** `GET .../sms/campaign-text` gives the opt-in text, which includes the third-party flow only while the
   override is in force. A campaign registered before the grant does not say so: update its registration at Twilio with the new text, and
   confirm it, before anyone relies on third-party consent (and again after the override ends).
4. **Contract fields.** The entitlement row's `contractRef` and `reason` record the contract and the dealer's indemnity acknowledgement.
5. **Automatic kill switch.** Granting it schedules `crm.consent.third_party_check` at once, then daily (a later period granted while one
   is current never postpones it). Over `Crm:ThirdPartyConsent:Window` (30 days) of texts sent on third-party consent (by claim time, so a
   send Twilio refused at once, 21610, counts), an opt-out rate above `MaxOptOutRate` (0.02) or a complaint rate (codes `ComplaintCodes`:
   30007, 21610) above `MaxComplaintRate` (0.003) ends the entitlement (`EffectiveTo = now`, on the `dp_killswitch` login), stops those sends
   and alerts operators (`platform.AuditLog` action `ThirdPartyConsent:KillSwitch`). Every run first checks that the `dp_killswitch` login
   can end an entitlement; when it cannot (connection or grant), the run writes the alert `ThirdPartyConsent:KillSwitchDown` and books the
   next day's check. A trip that fails books its next run an hour later. The job never gives up.
6. **Audit.** Who granted it, when and why, on the entitlement's audit trail.

The risk stays with DealerDynamo: carrier fines and reputation damage can reach the parent Twilio account. Keep it off unless a contract
requires it.

**Known limitation (follow-up).** The lead source is still taken from the lead's own `SourceName`, not bound to the intake route: an
allowlisted provider's token could post leads under another source's name. Until route-bound lead sources exist (a `LeadSourceId` on the
inbound address), the one-token-per-provider precondition above is what keeps sources apart.

### Verification checklist (spec 12)

Verify each with the providers (sandbox, test credentials or a test subaccount) before go-live, and record the answer in the release notes.
The optional live smoke tests (`tests/DealerPlatform.Crm.Tests/Live/ProviderSmokeTests.cs`) exercise the send clients: they run only when
`DP_LIVE_TWILIO_ACCOUNT_SID` and `DP_LIVE_TWILIO_AUTH_TOKEN` (the account's **test** credentials; magic numbers, nothing sent or charged) or
`DP_LIVE_SENDGRID_API_KEY`, `DP_LIVE_SENDGRID_FROM` and `DP_LIVE_SENDGRID_TO` (a sandbox-mode send, never delivered) are set, and are skipped
otherwise (never in CI by default).

**Twilio**

- [ ] **From and MessagingServiceSid together.** Every send names both the rooftop's number (`From`) and the brand unit's
      `MessagingServiceSid`. Confirm that `From` wins over the service's sender pool while the service's settings (ValidityPeriod, callbacks,
      compliance) still apply, and that a `From` outside the pool fails with **21711** (provisioning adds each number to the pool first).
- [ ] **ValidityPeriod.** The adapter clamps it to **36 000 s** (Twilio's documented maximum when written); confirm the maximum and that a
      messaging-service send honours it.
- [ ] **Expiry error code.** A text that expires in Twilio's queue comes back `failed` with an error code (expected **30036**, "validity
      period expired"). Today it is recorded as `Failed` with `ProviderFailureCode` `30036`, not as the reason `expired-quiet-hours` the
      spec names: confirm the code, then map it.
- [ ] **Paging.** The reaper's lookup reads `GET Messages.json?To=...&PageSize=100` and follows `next_page_uri` (relative, same subaccount
      only, at most 10 pages); Trust Hub and Messaging v1 lists follow `meta.next_page_url`. Confirm the field names and page-size limits.
- [ ] **STOP handling.** Can the default opt-out handling be disabled for a 10DLC subaccount by API, or only through Support (above)?
- [ ] **Send idempotency.** Confirm the Messages API offers none (the design assumes none; if it does, use it and simplify the reaper).
- [ ] **Error codes.** 21610 (opted out), 21211/21612/21614 (invalid recipient) and 30007 (carrier filtered) are mapped; confirm no other
      code needs a CRM action.
- [ ] **Connection overrides.** Confirm Twilio honours `#rc`/`#rp` on Messaging Service webhook URLs (inbound and status callback), as it
      does on a message's `StatusCallback`.
- [ ] **HELP under Advanced Opt-Out.** If Advanced Opt-Out stays on for a messaging service, confirm whether Twilio also answers HELP (the CRM
      answers HELP itself; two replies would go out).

**SendGrid**

- [ ] **Plan and subuser cap** for the expected number of groups; assigning parent IPs at subuser creation (`POST /v3/subusers` with
      `ips`).
- [ ] **API shapes.** `POST /v3/subusers`, `/v3/api_keys` (with `on-behalf-of`, scopes `mail.send`), `/v3/whitelabel/domains` (create,
      list, `/validate`), `/v3/user/webhooks/event/settings` and `.../settings/signed`, `DELETE /v3/asm/suppressions/global/{email}` and
      `/v3/suppression/bounces/{email}` (with `on-behalf-of`): confirm request and response fields against the current API reference.
- [ ] **Subdomains per subuser.** One parent domain's subdomains authenticated for different subusers.
- [ ] **Signed event webhook per subuser** with `on-behalf-of`: that enabling signing returns the public key, and when re-enabling rotates
      it (the previous key is kept for 24 h).
- [ ] **`from.name` punctuation.** The display name is sent as `from.name` unchanged: confirm SendGrid accepts commas, quotes, apostrophes
      and non-ASCII names, or sanitise them.
- [ ] **Event fields.** `sg_event_id`, `sg_message_id` (the send's `X-Message-Id` before its first dot) and `dp_message_id` from
      `custom_args` in every event type mapped above.

### Go-live checklist

- [ ] **Logins.** Create the **dp_killswitch** login, map it to a database user in role `dp_killswitch`, and set
      `ConnectionStrings:KillSwitch` on the Workers (they refuse to start without it, and outside Development/Test also when that login
      cannot end an entitlement). `usp_ApplyGrants` fails the deploy (50074) if the role
      holds more than dp_app plus UPDATE of an entitlement's end.
- [ ] **KEK on both hosts.** `Security:Kek:Provider=AzureKeyVault` and `Security:Kek:AzureKeyVault:KeyId` on the API **and** the Workers
      (both decrypt provider secrets; both refuse to start without a provider outside Development and Test), each identity with Key Vault
      Crypto User on the key.
- [ ] **`Webhooks:PublicBaseUrl`** set to the API's public https origin on both hosts, identical.
- [ ] **Platform credentials** in Key Vault or the environment: `Twilio:Parent:AccountSid`, `Twilio:Parent:AuthToken` (API only),
      `SendGrid:ParentApiKey` (API and Workers), `SendGrid:Ips`, `Email:SharedParentDomain`, `AzureDns:*` (API only).
- [ ] **DNS.** The shared parent domain delegated to the Azure zone, the API identity DNS Zone Contributor on it, the parent's DMARC and
      notice MX in place (above). The **API host can reach public DNS** (DMARC checks).
- [ ] **Subuser notices.** `dd*@<shared parent domain>` routed to the operations mailbox.
- [ ] **Twilio Support** ticket filed per new subaccount for STOP handling (above).
- [ ] **Throughput for brand units already Done before this deploy.** Brand units whose campaign step was Done before Plan 4 Task 14 are not
      polled again, so they pace at 60 per minute until an operator sets their throughput (`PUT .../sms/campaign/throughput`; Twilio's console
      shows the campaign's MPS; per minute = MPS × 60).
- [ ] **`webhook-update-failed` steps** (GET onboarding, `LastError`): re-run `messaging-service` or `subdomain` **within
      `Webhooks:RetiredRouteKeyGrace`** (7 days) of the failure.
- [ ] **RCSI must be on.** `READ_COMMITTED_SNAPSHOT` must be ON for the database (`SELECT is_read_committed_snapshot_on FROM sys.databases
      WHERE name = DB_NAME()` answers 1): plain reads on the send, callback and onboarding paths must not wait on rows another transaction
      holds, and chat's reads must not deadlock with its sends. The migrator does not switch it on.
- [ ] **Showroom, Workers.** The Workers must run the build with the showroom's personal push before anyone gets "You're up".
- [ ] **Showroom, return visits: people-encryption step (d) first.** Apply rollout step (d) of the [people data encryption
      runbook](people-data-encryption.md) (sections 5 and 5.4) before this build starts. Until then the migrator holds back every later
      migration and still exits 0, and the API and the Workers refuse to start: the log says `The database is missing <n> platform
      migration(s) of this build:` with their names, `ShowroomOpenVisitIndex` and `ShowroomVisitClientKey` among them (section 9). Finish step
      (d) while an earlier build serves, or with every instance stopped.
- [ ] **Showroom, return visits: the migration.** `ShowroomVisitClientKey` is additive, no backfill; building the filtered index reads the
      table and blocks writes to it meanwhile: apply at a quiet hour on a large table.
- [ ] **Showroom, the open-visit index is required.** The two reads of a store's open visits name `IX_ShowroomVisit_Open` in a hint and fail
      without it: never drop, disable or rename it.
- [ ] **Showroom, the open-visit reads on Azure.** Run the two open-visit reads once on a staging Azure SQL database before go-live (open the
      Showroom page, and end a visit of somebody in the up queue): the hint has only run on SQL Server 2022.
- [ ] **Showroom, return visits: the Workers too.** The Workers must run the same build, or a salesperson who is called back or handed a visit is
      never told.
- [ ] **Showroom, no overlap.** Deploys do not overlap: an older API instance writes walk-in events without who logged them, so a salesperson
      who logs their own walk-in would be told "You're up".
- [ ] **Kill switch off.** `Crm:Messaging:ForceLogging` unset or `false` (a warning is logged at startup when it is on outside Development).
- [ ] **Spec 12 checklist** above answered.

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

**Third-party lead consent versus the dealer's own (user decision 4).** Consent that arrives with an ADF lead (`CapturedBy =
ThirdPartyLead`) is either **strong** or **weak**. It is strong only when it came on the authenticated tokened ADF route
(`/intake/adf/{token}`) with proof: the structured disclosure plus an IP address or a consent certificate. Strong consent is recorded
`Written` with a `crm.ConsentEvidence` row. Everything else (no proof, or an email-ADF) is weak: recorded `Verbal`, no evidence. When the
number or address already has a dealer opt-in as its latest row:

| Dealer's latest opt-in | Strong third-party consent | Weak third-party consent |
|---|---|---|
| `Written` with evidence (a non-empty `EvidenceRef`: what automated texts need) | not recorded; the dealer's row stays the latest | not recorded |
| `Written` without evidence, `Verbal`, `InboundInitiated` | **recorded with its evidence, and becomes the latest row** | not recorded |

When it is written over a dealer opt-in, the third-party row is recorded at its **arrival** (server time), so it is the latest row even if
the dealer's row is newer than the date the provider claims; the claimed date is kept on its `crm.ConsentEvidence` row (`CapturedAt`).
Without a prior dealer opt-in the consent keeps the provider's date, as before. So a strong third-party opt-in replaces a weaker dealer
opt-in as the deciding row: automated and marketing texts then go only while the
third-party override (3A) holds in full, and are refused `sms-consent-third-party` otherwise (as they were before, for lack of written
dealer consent). A third-party opt-in never overrides an **opt-out**, strong or not. It never triggers the SendGrid suppression sync either:
only a dealer `Written` email opt-in does.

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

**Audience scope (user decision U8).** Scheduling needs `campaign.manage` at the campaign's rooftop (otherwise 404). Who the
campaign reaches is the segment limited by the tenant setting `CampaignAudienceScope` (tenant row only):

- `OwnStores` (the default when unset): the customers whose primary rooftop is one where the scheduling user holds
  `campaign.manage`. Customers with no primary rooftop are included only when that user holds `campaign.manage` at every rooftop
  of the tenant.
- `Group`: every customer of the tenant, including those with no primary rooftop.

The effective scope is stored on the campaign when it is scheduled, and recomputed from the user's current permissions and the
current setting on every reschedule and every edit (PATCH) while Scheduled; a campaign already sending keeps its snapshotted
audience. So a revoked permission or a changed setting applies at the next schedule or edit. The preview applies the same rule
with the caller's permissions, so its count matches what scheduling would send to. `CampaignAudienceScope` is an Operator-tier
setting (Plan 4): only `PUT /ops/tenants/{id}/settings/CampaignAudienceScope` (with a reason) changes it, and an unknown value is refused
there. A row written outside the API with an unknown value is treated as `OwnStores` and the key (never the value) is logged once per host.

**One send per address or number.** Customers who share an email address (or mobile number) get a campaign once: the first
customer processed is sent to and the others are recorded `Skipped` with reason `duplicate-contact`, across batches.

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
- `Crm:Campaigns:BatchSize` (default `200`, 1 to 1000): the most recipients one run of the campaign job attempts.
- **SMS pacing (Plan 4 Task 14).** All SMS campaigns of one brand unit share its throughput per minute (see "Campaign throughput" in section 3),
  further lowered per rooftop by the dealer setting `sms.campaignRatePerMinute`. An SMS run attempts at most what is left of the unit's budget
  for the last 60 s and comes back a minute later; when nothing is left it sends nothing and waits a minute (no recipient is skipped for
  pacing). Pacing applies when messages are queued: if dispatch falls behind, several minutes' batches can go to Twilio together.
- **Sending gate closed: the campaign pauses (user decision Q1).** Each run checks the sending gate for the campaign's rooftop and channel
  (entitlement, dealer switch `sms.enabled` / `email.enabled`, an active connection and sender, onboarding Live). When it is closed
  (`channel-not-entitled`, `channel-disabled`, `no-connection`, `channel-not-live` or any other gate reason) the run writes nothing: no
  recipient is skipped or failed, the campaign stays `Sending`, and the job checks again every `Crm:Campaigns:GateRecheckDelay` (default
  15 minutes). The campaign API shows `gateBlockedSince` (UTC) while it is paused, null otherwise. **Exception for `tenant-inactive`
  (Plan 5):** while the tenant is Suspended the campaign pauses with no time limit (`GateMaxWait` is not applied) and resumes on
  reactivation, with its original content; when the tenant is Closed every remaining recipient is recorded `Skipped(tenant-inactive)` at
  once and the campaign ends `Sent`. A campaign that comes out of a `tenant-inactive` pause into another block starts that block's
  24-hour clock afresh. The rest of this item applies to every other gate reason. The Workers log one Warning when the
  campaign first pauses and one Information line when it resumes (campaign id and reason slug only). When the gate reopens the campaign
  carries on where it stopped, with the normal batch size and SMS pacing; each recipient still gets at most one message. The pause starts a
  clock (`crm.Campaign.GateBlockedSince`); a run that finds the gate open clears it, so a block that clears and comes back starts a new
  clock. Once the gate has been closed for `Crm:Campaigns:GateMaxWait` (default 24 hours) without a break, the next run records every
  remaining recipient `Skipped` with the gate's reason (not counted against SMS pacing) and the campaign ends `Sent`, with one Warning. A
  very large audience may take a second run a second later. A paused campaign can be cancelled as usual. The allowance is different and
  unchanged: at the allowance, recipients are skipped with `allowance-exceeded` and the campaign carries on (section 3A).
  - **Messages already queued when the gate closes.** A campaign message is queued (and its recipient recorded `Sent`) before the Workers
    send it, and the gate is checked again then. If the gate fails it there, the message is `Failed` with the gate's reason and a timeline
    note ("… The campaign will send to this customer again when sending reopens"), nothing reaches the provider, and the recipient is given
    back to the campaign: pending again, and sent once when the gate reopens. If the campaign had already finished it goes back to
    `Sending` and its job runs again (it then pauses until the gate reopens). For a cancelled or deleted campaign the recipient stays
    recorded, as `Failed` with the gate's reason. Only gate reasons do this: allowance, undeliverable, consent and provider failures stay final.
  - **Quiet hours.** While every pending recipient is deferred by quiet hours, a run has nobody to attempt and does not check the gate, so
    the 24-hour clock neither starts nor resets until a run has someone to send to.
  - **A `Sending` campaign with no job.** The campaign job is retried with backoff and given up after 10 failed attempts (see the
    scheduler, section 6); a campaign whose job was given up stays `Sending` and nothing sends. To spot one (an administrative database
    connection: the app logins cannot read `platform.ScheduledJob`):
    ```sql
    SELECT c.TenantId, c.Id FROM crm.Campaign c
    WHERE c.Status = N'Sending' AND c.IsDeleted = 0 AND NOT EXISTS (SELECT 1 FROM platform.ScheduledJob j
        WHERE j.TenantId = c.TenantId AND j.Kind = N'crm.campaign.send' AND j.RefId = c.Id AND j.CompletedAt IS NULL AND j.FailedAt IS NULL);
    ```
    Find the cause in the Workers' log for that campaign id first. Then re-drive it by making its job due again:
    `UPDATE platform.ScheduledJob SET DueAt = SYSUTCDATETIME(), Attempts = 0, FailedAt = NULL, CompletedAt = NULL, LeaseUntil = NULL WHERE
    TenantId = @tenantId AND Kind = N'crm.campaign.send' AND RefId = @campaignId;` (this is what `platform.usp_ScheduleJob` does). It is
    safe: a run never sends a recipient twice, because each send is recorded in the transaction that queues it. Cancelling the campaign
    is the alternative.
  - `Crm:Campaigns:GateRecheckDelay` (default `00:15:00`, 1 minute to 6 hours): how long a paused campaign waits before checking the gate again.
  - `Crm:Campaigns:GateMaxWait` (default `1.00:00:00`, 1 hour to 7 days): how long a continuous block may last before the remaining
    recipients are skipped. Not applied to `tenant-inactive` (above).

---

## 6. Job scheduler and reporting

### Scheduler

The Workers host runs the job scheduler (lead response SLA, lead reconcile, revocation auto-convert, sales-process steps, message
sends, appointment reminders, campaign batches; Plan 4: the send reaper `crm.message.reap`, the onboarding reconciler
`crm.onboarding.reconcile` and the third-party consent kill switch `crm.consent.third_party_check`). It claims jobs across tenants on its own login and runs each job's handler as the
job's tenant on the app login.

- `ConnectionStrings:Scheduler` (*secret*): the **dp_scheduler** login. It can only execute the claim, complete, release and
  fail procedures. Required outside Development: without it no job would ever run, so the host refuses to start.
- `ConnectionStrings:KillSwitch` (*secret*): the **dp_killswitch** login of the daily third-party consent kill switch
  (`crm.consent.third_party_check`, Plan 4 Task 8). It is dp_app plus UPDATE of an entitlement's end (`EffectiveTo`, `UpdatedAt`,
  `UpdatedBy`) and nothing else; `usp_ApplyGrants` fails the deploy (50074) if the role holds more. Required outside Development.
- `Scheduler:MaxTransientAge` (default `00:15:00`, at most 1 day): how long after its due time a job keeps being retried after
  transient failures (deadlocks, timeouts) without counting attempts. After that, each failure counts; a job is given up after 10
  attempts with backoff. Each backoff moves the due time and opens a new window. Retries never resend a message: the two-phase send
  (top of this guide) claims it first, and an unknown outcome is failed, not retried.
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
| `CampaignAudienceScope` | **tenant row only** (a rooftop row is ignored). `OwnStores`: a campaign reaches the customers of the scheduling user's own stores; `Group`: every customer of the tenant. See section 5 | `OwnStores` |

---

## 8. Every setting

Environment variables use `__` for `:`. "Required" means required outside the Development and Test environments: the host refuses
to start without it, with a message that names the setting and never its value.

**The staff console in a deployment.** The API serves the console from its web root (`src/DealerPlatform.Api/wwwroot`), which only
`npm run build` in `src/DealerPlatform.Web` fills: run it before `dotnet publish src/DealerPlatform.Api`, and the build ships in the publish
output's `wwwroot`. Restart the API after replacing that folder: the web root is taken when the API starts, so an API that started without a
build serves none until it is restarted.

`Account:PasswordResetUrl` and `Account:InviteUrl` must point at the web app's `/account/reset-password` and `/account/accept-invite` pages on the public host (for example `https://app.dealer.example/account/reset-password`), because the emailed links open those pages.

| Setting | Environment variable | Host | Required | Default | Notes |
|---|---|---|---|---|---|
| `ConnectionStrings:App` | `ConnectionStrings__App` | API, Workers | yes (every environment) | none | *secret*; dp_app |
| `ConnectionStrings:Identity` | `ConnectionStrings__Identity` | API | yes (every environment) | none | *secret*; dp_identity |
| `ConnectionStrings:Platform` | `ConnectionStrings__Platform` | API | yes (every environment) | none | *secret*; dp_platform |
| `ConnectionStrings:Relay` | `ConnectionStrings__Relay` | Workers | yes (every environment) | none | *secret*; dp_relay |
| `ConnectionStrings:Scheduler` | `ConnectionStrings__Scheduler` | Workers | yes | none | *secret*; dp_scheduler |
| `ConnectionStrings:KillSwitch` | `ConnectionStrings__KillSwitch` | Workers | yes | none | *secret*; dp_killswitch (dp_app plus UPDATE of `platform.TenantEntitlement` EffectiveTo/UpdatedAt/UpdatedBy only): the third-party consent kill switch ends entitlements with it. Create a login, map it to a user, add the user to role `dp_killswitch`. The Workers hold no dp_platform login |
| `Crm:ThirdPartyConsent:*` | `Crm__ThirdPartyConsent__MaxOptOutRate`, `__MaxComplaintRate`, `__ComplaintCodes__0`..., `__Window`, `__MaxEndAttempts` | Workers | no; rates 0 to 1, window a positive time span, attempts at least 1 (a bad value stops the Workers at startup, naming the setting) | `MaxOptOutRate` 0.02, `MaxComplaintRate` 0.003, `ComplaintCodes` 30007, 21610, `Window` `30.00:00:00`, `MaxEndAttempts` 3 | kill switch thresholds (Plan 4 Task 8, section 3A) |
| `ConnectionStrings:Reporting` | `ConnectionStrings__Reporting` | API | no | falls back to `App` | *secret*; dp_app, read-only intent forced |
| `Redis:ConnectionString` | `Redis__ConnectionString` | API, Workers | yes | `localhost:6379` (refused outside Development) | *secret* when it carries a password |
| `Redis:Environment` | `Redis__Environment` | API, Workers | yes, not `dev` | `dev` | key prefix `dp:{env}:`; must match between API and Workers |
| `RabbitMq:Uri` | `RabbitMq__Uri` | Workers | yes, `amqp://` or `amqps://` | none | *secret*; the API never talks to the broker (it writes the outbox) |
| `Account:PasswordResetUrl` | `Account__PasswordResetUrl` | API | yes, https, not localhost | `https://localhost/account/reset-password` | |
| `Account:InviteUrl` | `Account__InviteUrl` | API | yes, https, not localhost | `https://localhost/account/accept-invite` | |
| `Account:Email:Provider` | `Account__Email__Provider` | API only | yes outside Development: without it the API refuses to start, because invitations and password resets would go nowhere (in Development they go to the mail folder, or are only logged); when set, `SendGrid` (case-insensitive) | none | chooses the sender of account emails (invitations, password resets) through the platform's own SendGrid account. In Development the mail folder (`Account:DevelopmentMailFolder`) wins when both are set |
| `Account:Email:FromAddress` | `Account__Email__FromAddress` | API only | yes when `Account:Email:Provider` is set; a plain address, checked at startup | none | the From address of account emails. Must be on a domain (or a verified sender) the SendGrid account has authenticated |
| `Account:Email:FromName` | `Account__Email__FromName` | API only | no; at most 200 characters, no line breaks | `DealerDynamo` | the From display name of account emails |
| `Account:Email:ApiKey` | `Account__Email__ApiKey` | API only | yes when `Account:Email:Provider` is set | none | *secret*; a SendGrid API key with the **Mail Send** permission only, for account emails. Not the parent key (`SendGrid:ParentApiKey`). Key Vault or environment only, never the database or the repo. Never logged |
| `Account:Email:Region` | `Account__Email__Region` | API only | no; `Global` or `Eu`, checked at startup | `Global` | the API region of the SendGrid account that sends account emails |
| `Security:Kek:*` | `Security__Kek__Provider`, `Security__Kek__AzureKeyVault__KeyId`, ... | API, Workers | yes (a provider; `Local` also needs `Security:AllowLocalKek=true`, not for real deployments) | none (`Local` in Development and Test) | the key-encryption key. Plan 4: the Workers decrypt provider connection secrets too, so they validate these settings at startup exactly as the API does. See [azure-key-vault.md](azure-key-vault.md) |
| `Crm:Webhooks:SigningKey` | `Crm__Webhooks__SigningKey` | API only | yes (Development and Test exempt); at least 32 bytes wherever set | none | *secret*; signs email and SMS webhooks |
| `Crm:Webhooks:PreviousSigningKey` | `Crm__Webhooks__PreviousSigningKey` | API only | no; at least 32 bytes when set | none | *secret*; verification only, during a key rotation |
| `Webhooks:PublicBaseUrl` | `Webhooks__PublicBaseUrl` | API, Workers | yes wherever a Twilio connection is active (checked on the first send that resolves to Twilio, and by every Twilio webhook, and by provisioning); checked at startup when set: an absolute http(s) URL without query or fragment everywhere, and outside Development and Test an **https** origin that is not `localhost` or a loopback address | none | the API's public origin. Twilio status callback URLs and the URLs given to Twilio and SendGrid are built from it, and Twilio signatures are verified against it (never against forwarded headers). Must be the same in the API and the Workers |
| `Webhooks:RetiredRouteKeyGrace` | `Webhooks__RetiredRouteKeyGrace` | API, Workers | no; a time span from 1 hour to 90 days, checked at startup | `7.00:00:00` (7 days) | how long a rotated-out provider webhook route key (`/webhooks/twilio/{routeKey}/...`, `/webhooks/sendgrid/{routeKey}/events`) still resolves, so late delivery receipts still arrive. The signature is verified either way |
| `SendGrid:ParentApiKey` | `SendGrid__ParentApiKey` | API, Workers | yes wherever a SendGrid connection is active (checked on the first send that resolves to SendGrid, and by the `crm-email-suppression` and `crm-email-bounce-clear` consumers; the latter only when the tenant has a SendGrid connection); the API needs it for email provisioning (`.../onboarding/email/*` answer 503 `sendgrid-parent-not-configured` without it); the Workers' reconciler uses it to validate waiting subdomains | none | *secret*; the SendGrid parent account key, used only `on-behalf-of` a dealer group's subuser: to lift its global unsubscribe and bounce suppressions after a Written re-opt-in (never spam reports), and to provision subusers, keys, domains and event webhooks. Key Vault or environment only, never the database or the repo. Sends use the subuser key stored in the connection secret |
| `Twilio:Parent:AccountSid` | `Twilio__Parent__AccountSid` | API only | yes for SMS onboarding provisioning (the ops `.../onboarding/sms/*` actions answer 503 `twilio-parent-not-configured` while it or the token is missing); never needed for sending | none | the Twilio parent (ISV) account SID. Used only to create, find and read dealer subaccounts. Not given to the Workers: the onboarding reconciler polls with each dealer's own subaccount credentials |
| `Twilio:Parent:AuthToken` | `Twilio__Parent__AuthToken` | API only | as `Twilio:Parent:AccountSid` | none | *secret*; the parent account's auth token. Key Vault or environment only, never the database or the repo |
| `SendGrid:Ips` | `SendGrid__Ips__0`, `SendGrid__Ips__1`... (or one comma-separated value) | API only | yes for the ops `.../onboarding/email/subuser` action (503 `sendgrid-ips-not-configured` otherwise) | none | the SendGrid parent account's sending IPs assigned to each new subuser. Not a secret, but not committed |
| `Email:SharedParentDomain` | `Email__SharedParentDomain` | API only | yes for email onboarding provisioning (503 `email-domain-not-configured` otherwise) | none | the platform-owned parent sending domain; each dealer group sends from `{tenantSlug}.{this}`. Must be the Azure DNS zone or a subdomain of it. Never in the repo. The SendGrid parent key for provisioning is `SendGrid:ParentApiKey` (the same setting as the suppression sync's) |
| `AzureDns:SubscriptionId`, `AzureDns:ResourceGroup`, `AzureDns:ZoneName` | `AzureDns__SubscriptionId`... | API only | yes for the ops `.../onboarding/email/subdomain` action (503 `dns-not-configured` while any is missing) | none | the Azure DNS zone of the shared parent domain. Authentication is the API's managed identity (`DefaultAzureCredential`), which needs DNS Zone Contributor on that zone only; no secret is configured |
| `Twilio:Parent:PrimaryCustomerProfileSid` | `Twilio__Parent__PrimaryCustomerProfileSid` | API only | no | none | the parent's approved primary Trust Hub customer profile (`BU…`); when set, assigned to each dealer's secondary customer profile (Twilio's ISV flow). Not a secret |
| `Crm:Unsubscribe:SigningKey` | `Crm__Unsubscribe__SigningKey` | API, Workers | yes; at least 32 bytes wherever set | none | *secret* |
| `Crm:Unsubscribe:PreviousSigningKey` | `Crm__Unsubscribe__PreviousSigningKey` | API, Workers | no; at least 32 bytes when set | none | *secret*; rotation only |
| `Crm:Unsubscribe:PublicBaseUrl` | `Crm__Unsubscribe__PublicBaseUrl` | API, Workers | yes, https, not localhost | `https://localhost` in `appsettings.Development.json` only | |
| `Crm:Campaigns:BatchTimeBudget` | `Crm__Campaigns__BatchTimeBudget` | Workers | no | `00:00:20` | at most 10 minutes |
| `Crm:Campaigns:BatchSize` | `Crm__Campaigns__BatchSize` | Workers | no | `200` | 1 to 1000 |
| `Crm:Campaigns:GateRecheckDelay` | `Crm__Campaigns__GateRecheckDelay` | Workers | no; checked at Workers startup | `00:15:00` | 1 minute to 6 hours; how often a campaign paused by a closed sending gate checks again (section 5) |
| `Crm:Campaigns:GateMaxWait` | `Crm__Campaigns__GateMaxWait` | Workers | no; checked at Workers startup | `1.00:00:00` | 1 hour to 7 days; after this much continuous block the remaining recipients are skipped with the gate's reason (section 5). Not applied to `tenant-inactive`: a Suspended tenant's campaign pauses without limit, a Closed tenant's is skipped at once (section 5) |
| `Crm:Sms:Provider` | `Crm__Sms__Provider` | API, Workers | no | `Logging` (appsettings.json) | informational only: the provider of each send comes from the tenant's connection (section 3A). When set it must name a known provider (`Logging`, `Twilio`, `SendGrid`, any case), else both hosts refuse to start |
| `Crm:Email:Provider` | `Crm__Email__Provider` | API, Workers | no | `Logging` (appsettings.json) | as `Crm:Sms:Provider` |
| `Crm:Messaging:ForceLogging` | `Crm__Messaging__ForceLogging` | API, Workers | no; `true` or `false` | `true` in Development, `false` elsewhere | the kill switch: every send goes to the Logging provider (no customer receives anything); the gate's entitlement, switch and liveness checks still apply. Warned at startup when on outside Development. In Development and Test a tenant with no connection at all also sends to the Logging provider; elsewhere it is refused (`no-connection`) |
| `Crm:Sending:LeaseDuration` | `Crm__Sending__LeaseDuration` | API, Workers | no; 1 minute to 1 hour (checked at Workers startup) | `00:05:00` | how long a claimed (`Sending`) message may take to record its outcome before the reaper looks at it |
| `Crm:Sending:LookupGrace` | `Crm__Sending__LookupGrace` | API, Workers | no; 1 minute to 24 hours (checked at Workers startup) | `00:10:00` | how long past the lease the reaper waits for a callback or a definite lookup; after it, unresolved is `send-outcome-unknown` |
| `Crm:Sending:MaxAttempts` | `Crm__Sending__MaxAttempts` | API, Workers | no; 1 to 20 | `3` | the most claims (provider calls) per message; a requeue past it fails the message (`send-attempts-exhausted`) |
| `Crm:Onboarding:ReconcileBatchSize` | `Crm__Onboarding__ReconcileBatchSize` | Workers | no; 1 to 100 (any other value stops the Workers at startup, naming the setting) | `10` | the most waiting onboarding steps one reconciler run polls per tenant |
| `Scheduler:MaxTransientAge` | `Scheduler__MaxTransientAge` | Workers | no | `00:15:00` | at most 1 day |
| `Scheduler:PollInterval`, `BatchSize`, `LeaseDuration`, `LeaseMargin`, `MinimumRunTime` | `Scheduler__PollInterval`, ... | Workers | no | `00:00:05`, `50`, `00:02:00`, `00:00:10`, `00:00:10` | |
| `Consumers:MaxTransientAge` | `Consumers__MaxTransientAge` | Workers | no | `1.00:00:00` (24 h) | a message failing transiently is retried (first retry queue, no retry used) until its first transient failure is this old, then parked; positive, at most 7 days |
| `Consumers:RetryDelays` | `Consumers__RetryDelays__0`, `__1`, ... | Workers | no | `00:00:05`, `00:00:30`, `00:05:00` | one entry per counted retry before parking. Configured entries **replace** the three defaults. Each positive and at most 24 h, at most 10 entries |
| `Consumers:Prefetch` | `Consumers__Prefetch` | Workers | no | `16` | unacknowledged messages per consumer channel |
| `Consumers:RepublishConfirmTimeout` | `Consumers__RepublishConfirmTimeout` | Workers | no | `00:00:05` | wait for the broker to confirm a retry or parking copy; on timeout the consumer restarts |
| `OutboxRelay:BatchSize`, `PollInterval` | `OutboxRelay__BatchSize`, ... | Workers | no | `100`, `00:00:01` | |

**Logging.** `Logging:LogLevel:*` works as usual, with one exception enforced in code (Plan 4 Task 15): `Microsoft.AspNetCore.Hosting.Diagnostics`
is always off, and `Microsoft.AspNetCore.Routing.Matching` and `Microsoft.AspNetCore.Server.Kestrel.BadRequests` never log below
Information, because they write the raw request path (route keys and tokens). The API's own request log,
`DealerPlatform.Api.Hosting.RequestLoggingMiddleware` (Information), replaces them with those path segments redacted (section 3A).

The forwarded-headers settings (`Hosting:KnownProxies`, `Hosting:KnownNetworks`) and `Realtime:AllowedOrigins` are platform
settings, not CRM ones, but the per-IP limits above depend on them: behind a reverse proxy, configure the proxy as known so the
client IP is the caller's, not the proxy's.

---

## 9. Start-up check and health checks

**The database must have every migration of the build.** When they start, the API and the Workers compare the migrations applied to the
database, those of the platform and those of the account store, with the ones they were built with. This runs in every environment and has no
setting. Always run the migrator of a build before you start that build.

| What they find | What happens | What the log says |
|---|---|---|
| Every migration is applied | They start. | `The database has all <n> migrations of this build.` (Information) |
| Migrations are missing | They refuse: the process ends with exit code 1. | `The database is missing <n> platform migration(s) of this build: <ids>. Run the migrator before starting this build.` (Error; a second line for `account` migrations) |
| The database has migrations the build does not know | They start: an application may be rolled back while the database stays. | `The database has <n> migration(s) that this build does not know: <ids>.` (Warning) |
| The database answers, but the history cannot be read | They refuse, as above. The migrator of this build has not completed on the database, or the login lost EXECUTE on `platform.usp_ListAppliedMigrations`; the migrator puts it back. | `The database answers, but its migration history cannot be read by the application's login (SQL error <n>)` (Error) |
| The database cannot be reached, in up to three attempts of at most 5 seconds each | Nobody refuses, and nothing is said about migrations; see below. | `The database cannot be reached (<reason>), so its schema is not verified.` |

Both read the history on `ConnectionStrings:App` (role `dp_app`), which may run that one procedure and has no right on the history tables.

**While the database cannot be reached** the processes keep running and ask it again every 5 seconds:

- The **API** listens but serves nothing: `/health/live` answers 200, `/health/ready` 503, and every other request 503 with
  `Retry-After: 5`. It logs an Error at once and then a Warning every minute, `The database still cannot be reached (<reason>), so its schema
  is not verified.`, with the reason of that moment (a SQL error number or `time-out`). When the database answers and is
  current, it serves without a restart; when migrations are missing, it logs them, stops, and ends with exit code 1.
- The **Workers** hold their whole start: no message is relayed or consumed and no job runs. They log a Warning at once and then every minute.
  They wait for the first answer without a limit.

Told to stop while they wait, both end with exit code 0. A refusal by the people data encryption check
([its runbook](people-data-encryption.md), section 4.5) also ends the process with exit code 1.

A database that goes away later does not change the outcome of this check; the `sql-*` checks report it.

**Health routes (API, no sign-in).** `/health/live` answers 200 while the process runs and checks nothing else: use it to decide about a
restart. `/health/ready` answers 200 or 503: use it to decide whether the instance gets requests. It names each check and its status, never an
error text.

| Check | Not healthy when |
|---|---|
| `schema` | the database is not yet known to have every migration of the build (503) |
| `sql-app`, `sql-identity`, `sql-platform` | that login cannot reach the database (503) |
| `redis` | Redis cannot be reached: `Degraded`, still 200, because the API works without it |

**The Workers have no address to ask.** They check `rabbitmq` at intervals and log `Health check rabbitmq is <status>` (Warning) while it is not healthy. Their start-up
warning above is the sign that the schema is not verified: the checks at intervals begin only after that. The check `schema` is registered
there too, for a probe that asks the process's own health service.
