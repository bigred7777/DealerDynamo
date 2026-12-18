# Dealer accounts, viewing as a dealer and bring-your-own provider accounts: staff guide

This guide is for DealerDynamo staff who onboard and support dealers. It explains what each account status does, how to suspend,
reactivate and close a dealer, how to view and change things as a dealer, what the dealer administration area and the staff dealer list
show, and how to connect a dealer who brings their own Twilio or SendGrid account. It ends with every reason code you may see, what it
means and what to do, a list of what still has to be checked against real provider accounts before the first dealer goes live, and the
rules behind chat (section 9; how to use Dealer chat is in the [dealer chat guide](chat.md)).

This guide describes the rules: what you can do and what happens. Where to click in the staff console is in the
[staff console guide](staff-console.md), including "Viewing as a dealer". What the dealer's administrators see and do is in the
[dealer administration guide](dealer-admin.md). The technical setup (settings,
lead intake, provider webhooks, the managed onboarding steps) is in the [CRM operations guide](crm-intake.md).

> The repository is public. Never paste a dealer's keys, tokens, phone numbers, real domains or account ids into a ticket, a chat or this
> guide. The examples use placeholders such as `dealer.example.com`.

---

## Words used in this guide

| Word | Meaning |
|---|---|
| Dealer | A dealer group: one customer of DealerDynamo, with one or more stores. |
| Store | One dealership location of a dealer (called a rooftop in the system). |
| Staff console | The part of the application DealerDynamo staff use to look after every dealer. |
| Dealer administration area | The part of the application a dealer's own administrators use to see their onboarding, contract limits, usage and provider keys. |
| Account status | Trial, Active, Suspended or Closed. It decides whether the dealer can use the platform at all. |
| Contract limits | What the dealer's contract includes, for example texting, email and monthly allowances (called entitlements in the system). |
| Managed account | DealerDynamo runs the Twilio or SendGrid account for the dealer. This is how dealers were set up before this release. |
| Bring-your-own account | The dealer uses their own Twilio or SendGrid account, and gives us keys to it (called dealer-owned in the system). |
| Keys | The credentials that let the platform use a provider account: for Twilio an Auth Token (and optionally an API key pair), checked against the Account SID staff saved on the connection; for SendGrid an API key. |
| Webhook address | A web address a provider calls to tell us about something: an incoming text, a delivery result, an email bounce. |
| Messaging service | A Twilio object that groups a dealer's texting numbers and holds the webhook addresses for incoming texts and delivery results. |
| Texting registration | The brand and campaign a dealer registers with US carriers (10DLC) before they may send business texts. Not the same as a marketing campaign. |
| Marketing campaign | A message the dealer sends to many customers at once from the CRM. |
| Follow-up sequence | The automatic texts and emails of a sales process, sent to a lead one step at a time (called an enrollment in the system). |
| Reason code | A short code, such as `tenant-inactive`, that the system shows when it refuses or holds something. The table at the end explains each one. |
| Live | A channel (texting or email) is live at a store when its onboarding is finished and the store may send on it. |
| Support conversation | The one chat conversation between a dealership and DealerDynamo, shared by all staff and by the dealer's users who may use support (called the support thread in the system). |
| Waiting | A dealership whose last support message is its own, with no staff reply since. |

---

## 1. Account status

Every dealer has one of four account statuses. Staff change it by hand; nothing changes it automatically.

| Status | Meaning | Dealer's users | Sending | New leads | Customer replies | STOP replies | Website | Staff |
|---|---|---|---|---|---|---|---|---|
| Trial | Live, not yet paying. May have a trial end date. | Can use the platform | Yes | Processed | Delivered as usual | Recorded and confirmed | Online | Full access |
| Active | Live and paid. | Can use the platform | Yes | Processed | Delivered as usual | Recorded and confirmed | Online | Full access |
| Suspended | Switched off, can come back. | Locked out | No (only STOP and HELP answers) | Kept, processed on reactivation | Kept quietly | Recorded and confirmed | Offline | Can view and change settings as the dealer |
| Closed | Switched off for good. | Locked out | No (only STOP and HELP answers) | Refused | Dropped | Recorded and confirmed | Offline | Can see the dealer in the staff console; no view-as-dealer session |

"Website" is a rule for later: the Websites product does not serve pages yet. When it does, it must check the dealer's status and show
nothing for a Suspended or Closed dealer.

### What happens while a dealer is Suspended

**The dealer's users** are locked out of the application as soon as the status changes (at most about a minute later on a busy system).

**Texts and emails** are not sent. Each one the system tries to send is marked not sent with the reason code `tenant-inactive`, and
nothing reaches Twilio or SendGrid. A message that was already on its way to the provider at the moment of the change still goes. Test
messages for onboarding are not sent either, so finish onboarding tests before you suspend a dealer, or after you reactivate.

**STOP and HELP are always answered.** A customer who texts STOP is opted out and gets the usual confirmation, whatever the dealer's
status. HELP gets its usual reply. Opt-outs, unsubscribe links, delivery reports and bounces from Twilio and SendGrid are recorded in every
status. The opt-out itself is always recorded, but the confirmation text can only go out while the dealer still has texting in its contract,
a working texting connection and its number. Keep those in place while a dealer is Suspended, and do not end them when you close a dealer
if STOP confirmations still matter.

**Marketing campaigns pause** for as long as the suspension lasts, however long that is. No recipient is skipped because of the
suspension. When you reactivate the dealer, each paused campaign carries on where it stopped, within about 15 minutes, and sends its
original content, however old that content now is. If a campaign should not go out after a long suspension, cancel it before you
reactivate.

**Follow-up sequences keep running** (a decision the product owner made). Each automatic step that falls due during the suspension is
marked not sent (`tenant-inactive`) and the sequence moves on to its next step. So a lead who was partway through a sequence may have used
up its remaining steps by the time the dealer is reactivated. Those steps are not sent later.

**Appointment reminders** that fall due during the suspension are not sent, and they are not sent later either. Be aware that the
appointment still records its reminder as sent, although nothing went out.

**New leads are kept, not processed.** Lead providers get their usual answer, so they do not retry or complain. The leads are stored in a
held state. They do not trigger the "lead not processed" alarm. When you reactivate the dealer, a background job releases them in the
order they arrived, in batches, and each becomes a normal lead (routed, assigned and alerted as usual). The lead keeps its true arrival
time, but its response clock (the dealer's lead response target, and the response times in reports) starts when it is released, not when
it arrived: the suspension is not the sales team's delay, so a released lead does not count as answered late the moment it appears.

**Customer replies are kept quietly:**

- A reply from a known customer goes into that customer's conversation. Nobody at the dealer is notified; they see it when they come back.
  The reply is still checked for opt-out wording: if it looks like an opt-out, it is flagged for review and, if nobody decides, becomes an
  opt-out on the usual schedule (two business days). The reply also stops that customer's follow-up sequence, as any reply does. If the
  wording is unclear rather than an opt-out phrase (for example "wrong number"), managers are alerted when the review is due, even if the
  dealer is still suspended.
- A text or email from someone the dealer does not know is held. On reactivation it becomes a lead, with the message in the new lead's
  conversation, and staff at the dealer are notified then.

**Staff** can still open the dealer in the staff console and view or change ordinary settings as the dealer (section 3).

**Chat.** The dealer's users cannot chat (they cannot sign in). Staff can still read the support conversation and write in it; the
dealer sees those messages on reactivation (section 9).

### What happens when a dealer is Closed

- The dealer's users are locked out, and nothing is sent except STOP and HELP answers.
- New leads are refused. Lead providers get the same answer as for an address that does not exist. Nothing is stored.
- Ordinary customer replies are dropped. A STOP is always recorded, and confirmed while the dealer still has texting in its contract, a
  working texting connection and its number (section 1). An email opt-out is recorded.
- Marketing campaigns that were still sending end at their next scheduled run, which is within about 15 minutes: every remaining
  recipient is then recorded as skipped with `tenant-inactive`.
- Leads that were held while the dealer was Suspended are never processed. A lead that was being processed at the very moment the dealer
  was closed is refused too (`tenant-closed`), never held.
- The dealer is hidden from the staff dealer list unless you ask for closed dealers. You can still open it in the staff console, but you
  cannot start a view-as-dealer session for it, so you cannot open its dealer administration area or change anything as the dealer.
  Without a session you can still look at its ordinary data read-only (section 3).
- The support conversation stays readable by staff, but nobody can write in it: a staff reply is refused with `tenant-closed`. The
  dealer stays in the Dealer chat inbox and is never counted as waiting (section 9).
- **Closing cannot be undone.** A Closed dealer can never be given another status.

---

## 2. Changing a dealer's status

You can move a dealer between Trial, Active and Suspended in any direction, and close a dealer from any status.

- **A reason is required** for every change (up to 500 characters). It is kept in DealerDynamo's own records with your staff account.
  The dealer's own History shows the change as made by "DealerDynamo staff" and never the reason.
- **Trial** can take an end date, which must be in the future. The date is shown in the dealer list. Nothing happens when it passes: the
  dealer stays on Trial until you change the status. Setting Trial again without a date removes the date. A date can only be given with
  Trial; any other status removes it.
- **Suspend** when a dealer must be switched off for now (for example unpaid invoices). Everything in section 1 applies at once.
- **Reactivate** by setting the status to Active (or Trial). The held leads are released by a background job, paused campaigns resume,
  and the dealer's users can sign in again. If the held leads do not appear (the background job stops trying after 10 failed attempts),
  set the status to Active again with a reason: that starts the release again, and leads already released are not released twice.
- **Close** only when the dealer is leaving for good. It cannot be undone: trying to change a Closed dealer's status is refused with
  `tenant-closed`.

---

## 3. Viewing as a dealer (impersonation sessions)

Staff can act as the dealer's administrator, for example to walk a dealer through their settings or to change a setting for them. This
is called impersonation.

**Starting a session.** You choose the dealer and give a reason. The reason is required and recorded. You get a session that lasts
**30 minutes**. You need a session for any change, and also just to look at the dealer administration area.

**Renewing.** Only the staff member who started a session can renew it, and only while it is still running. Each renewal gives another
30 minutes from that moment. No session can last more than **8 hours** from its start, however often it is renewed. Once a session has
expired or ended it cannot be renewed: the renewal is refused with **409**, problem type `impersonation-expired` and no `reasonCode`
(unlike the session refusals below, which are 403 with a `reasonCode`). Start a new one, with a reason. The staff console warns at 5
minutes left and offers "Stay 30 more minutes"; it shows the time left from the server's clock, so a session the server still lists as
open is treated as open even when the browser's clock says it is over.

**Ending.** Any staff member can end any session, at any time. Ending only takes access away.

**Finding open sessions.** `GET /ops/tenants/{id}/impersonation` (`listImpersonationSessions`) lists the dealer's open sessions (started,
not ended, not expired), newest first: when each started, when it expires, and whether it is yours. It never shows who started a session or
why. A Closed dealer has none to show (its sessions no longer work), and an unknown dealer is not found. Use it to pick up your own session
again, for example after reloading the page, or to find a session to end.

**Why a session stopped.** A request made in a session that no longer works is refused (403) with a reason code:
`impersonation-expired` or `impersonation-ended` when it is your session and it expired or was ended, `tenant-closed` when the dealer has
been closed, and `impersonation-invalid` in every other case (an unknown session, or one that belongs to another staff member or another
dealer). The code never tells you anything about another staff member's session.

**What you can change in a session:** only the dealer's ordinary settings, the ones the dealer could change themselves, such as quiet
hours, the postal address, appointment reminder timing and template, the lead response target, the email sender name, the texting sender
name, the campaign sending rate, and whether texting and email are switched on.

**What you cannot do in a session:**

- change contract limits or staff-only settings (do those in the staff console, as yourself);
- clear a store's own value so that it follows the group value again (do that in the staff console, with a reason);
- enter, replace or read provider keys (the dealer enters them, or staff enter them in the staff console, never while viewing as the dealer);
- invite, change, deactivate or reactivate the dealer's people, or send them an invitation (the People pages are read only in a session,
  and the server refuses every People write while viewing as the dealer: 403), or manage roles or sign-in methods;
- change templates, lead routing rules or sales processes.

**Which dealers.** You can start a session for a Trial, Active or Suspended dealer. You cannot start or renew one for a Closed dealer
(`tenant-closed`), and an open session stops working if the dealer is closed. A Closed dealer is still visible in the staff console.

**Without a session.** You can still look at a dealer's ordinary data as the dealer, read only, for any dealer including a Closed one. You
cannot open the dealer administration area that way, and you cannot change anything. Every such look is recorded against you.

**Everything is recorded.** Every change made in a session is recorded against you, with the session's reason. The dealer's own history
shows "DealerDynamo staff", never your name, along with when each session started and, if it was ended, when. A session that simply
expires has no end entry.

---

## 4. The dealer administration area

The dealer administration area shows a dealer's administrators their own account: status and trial end date, whether each channel uses a
managed or bring-your-own account and whether it is live at every store, onboarding progress (read only, with a plain message for any
problem), contract limits (read only), this month's usage and warnings per store, approved lead sources (read only), their provider
connections, their people (section 4.1), and a history of changes.

The overview names the dealer and lists every one of its stores by name. Usage can be read for all stores at once
(`GET /api/admin/usage/stores`: the group's own usage first, then each store), with the same figures as reading each store on its own.
Approved lead sources are shown on the "Contract and limits" page.

The history has one entry per change, newest first. Each entry says what changed (a setting, a contract limit, a provider connection, the
account status, a staff session starting or ending, or a person; the field `what`), which setting and which store where that applies (`settingKey`
and `rooftopId`), when, and who: the user's name,
"DealerDynamo staff" for anything staff did, or "DealerDynamo" for the platform itself. It never shows a setting's value, a reason, or a
staff member's name. A change staff make in the staff console appears once, not twice. When staff replace a contract limit, the history
shows two entries at the same moment: the old limit ended and the new one granted.

A dealer's users who can change settings can also clear a store's own value, so that the store follows the group value again
(`DELETE /api/settings/{key}?rooftopId=`, `clearSetting`). Only a store's value can be cleared, never the group value, and only for the
dealer's own settings, at a store where the user may change settings. The quiet hours that the store would follow must still be a valid
window, as when staff clear a value. Staff cannot do this while viewing as the dealer.

In bring-your-own mode, this is where the dealer's administrator enters or replaces their provider keys: for Twilio the Auth Token
(and optionally an API key pair), never the Account SID, which staff save when they create the connection and against which the
dealer's keys are checked; for SendGrid the API key. The dealer's keys never switch a new connection on: staff do that in the Keys step.
The keys are never shown back: only the last few characters, when they were set and by whom.

**Who can open it.** Only a user who is an administrator (the Group Admin role) at **every** store of the dealer. A General Manager
cannot open it, and neither can an administrator of only some of the stores.

> When a store is added to a dealer, the dealer's administrators must be given the administrator role at the new store too. Until they
> are, none of them can open the dealer administration area.

### 4.1 People (user management)

A dealer's administrators add and manage the dealership's own people on the "People" page of the dealer administration area (how they
use it: the [dealer administration guide](dealer-admin.md), "People"). Staff do not manage a dealer's people. The staff console creates
the first administrator with the dealer, and its dealer page has "People and access" ([staff console guide](staff-console.md), "People and
access") for a dealer that cannot help itself: staff can send an administrator's invitation again, invite a new administrator, make an
Active person an administrator, and reset the two-factor of anyone who has joined. Nothing else: staff cannot edit names or roles,
deactivate, reactivate or withdraw. While viewing as the dealer, staff see People and each person read only, and none of these tools
works there.

**What staff see of a dealer's people.** `GET /ops/tenants/{id}/people` (`listTenantPeople`) lists every person of the dealership with
`userId`, `displayName`, `state` (Invited, Active, Deactivated, as the dealer reads it), `isAdministrator` and `joined` (whether they have
a sign-in account), and nothing else: never an address or a role. It reads a Closed dealer like any other. The dealer read
(`GET /ops/tenants/{id}`, `getTenant`) still carries `pendingAdministrators: [{userId, displayName}]` (Invited, never joined, Group Admin
at every store); the web uses the list instead.

**Endpoints** (under `/api/admin`, so the caller must be an administrator, Group Admin, at every store; none is allowed while viewing as
the dealer):

| Endpoint | Operation | What it does |
|---|---|---|
| `GET /api/admin/people` | `adminListPeople` | Everyone: id, name, address, state, `isYou`, `isAdministrator`, invitation expiry, whether the invitation was withdrawn, role ids per store. Readable while viewing as the dealer. |
| `GET /api/admin/people/options` | `adminGetPeopleOptions` | The stores and the roles that can be given, each with a one-line description (Group Admin left out: it is the Administrator switch). Readable while viewing as the dealer. |
| `POST /api/admin/people` | `adminInvitePerson` | Invites a person: creates them as Invited with their roles and emails the link. 201 with the person and `invitationSent` (false when the email failed: the person still exists). |
| `PUT /api/admin/people/{id}` | `adminUpdatePerson` | Name, Administrator and roles per store, in any state. Never the address. |
| `POST /api/admin/people/{id}/invitation` | `adminSendInvitation` | Send again (a new link; the earlier one stops working), or invite again after a withdrawal. 204. |
| `POST /api/admin/people/{id}/deactivate` | `adminDeactivatePerson` | Deactivates a person who joined, or withdraws an invitation. 204, also when nothing changes. |
| `POST /api/admin/people/{id}/reactivate` | `adminReactivatePerson` | Makes a deactivated person who had joined Active again, with the same roles. 204. |
| `POST /api/admin/people/{id}/two-factor-reset` | `adminResetPersonTwoFactor` | Resets the two-factor of a colleague who joined (see "Two-factor reset" below). 200 `{noticeSent}`. The screens offer it for an Active colleague only; the endpoint also takes a Deactivated one. |

**Staff endpoints** (under `/ops/tenants/{tenantId}`: operators only, with two-factor; a dealership user gets 403. The list and all four
writes also refuse, with 403, a request that carries the "view as" header; a write whose request cannot be read is refused first, with 400):

| Endpoint | Operation | What it does |
|---|---|---|
| `GET .../people` | `listTenantPeople` | The list above. Not audited. |
| `POST .../users/{userId}/invite` | `resendInvite` | Sends an Invited person's invitation again (a new link; the earlier one stops working). 204. No reason asked. |
| `POST .../administrators` | `inviteTenantAdministrator` | `{email, displayName, reason}`: a new Invited person with Group Admin at every store and a 7-day invitation, through the dealer's own address and name rules. 201 `{userId, invitationSent}` (false when the email failed: the invitation stands). |
| `POST .../people/{userId}/administrator` | `makeTenantAdministrator` | `{reason}`: an Active person gets Group Admin at every store (their other roles stay). 200 `{noticeSent, alreadyAdministrator}`; for someone who already is one, `alreadyAdministrator: true` and nothing is changed, recorded or emailed. |
| `POST .../people/{userId}/two-factor-reset` | `resetTenantPersonTwoFactor` | `{reason}`: resets the two-factor of a person who joined, Active or Deactivated. 200 `{noticeSent}`. |

Every staff people write (these four) takes the dealership's People lock, as the dealer's own People writes do, so staff and the dealer's
administrators change a dealership's people one at a time (503 `service-unavailable` if the lock is not granted within 10 seconds). Each
refuses a Closed dealer with 409 `tenant-closed` and an unknown one with 404; a Suspended dealer is served like any other. The three that
take a `reason` need it 1 to 500 characters after trimming, with at least one visible character (400 `validation-failed` otherwise,
checked before anything is read).

The "view as" header allow-list in the web app is twelve operations: the ten from before and the two People reads. No People write is
on it, and the server refuses them under impersonation anyway.

**Rules.**

- A person needs Administrator, or at least one role at one store. Administrator gives Group Admin at every store; switching it off
  removes it everywhere.
- Name: 1 to 100 characters after trimming, with no hidden or control characters (the zero-width joiners some Persian and Indic names
  need are allowed). Address: trimmed, at most 254 bytes in UTF-8, one plain mailbox; unique within the dealership. Two addresses are the
  same when they are equal after removing surrounding spaces, Unicode form C and upper case (the address fingerprint; people data
  encryption, [people-data-encryption.md](people-data-encryption.md) section 9 lists the spellings that changed side). Nothing is said about other dealerships: an address that already has an account elsewhere can be invited, and the person
  is told on the acceptance page that the address already has an account (the invitation stays unaccepted).
- The invitation lasts 7 days, works once, and only the newest link works. The token is never returned by an endpoint, logged or
  audited.
- At most **20 invitation emails per dealership per hour** (invitations, send-agains and invite-agains together, counted only for real
  attempts). Over
  it: 429 with `Retry-After`. The limit fails open if Redis is down.
- **Two guards.** You cannot deactivate yourself or switch off your own Administrator (409 `cannot-change-yourself`). The dealership
  always keeps at least one Active administrator; an Invited administrator does not count (409 `last-administrator`). Every People write
  takes a lock for the dealership and then re-reads the caller from the database: a caller who is no longer an Active administrator is
  refused (403) and nothing changes. Because of that re-check, `last-administrator` cannot be reached through the screens or the API
  today (the caller is always a remaining Active administrator); it stays as an invariant inside the transaction.
- **Two-factor reset.** It removes the person's authenticator and every recovery code, switches two-factor off on their account and changes
  its security stamp, so every session and live chat connection of the account ends at its next check (within 60 seconds), and a
  password-reset link sent before it no longer works. It never changes the password. At the next sign-in the person enters their password
  and is taken through setting up an authenticator app and saving ten new recovery codes, as a new person is. It is refused for a person
  who never joined (409 `person-not-joined`) and, on the dealer's side, for the caller themselves (409 `cannot-change-yourself`: another
  administrator or staff do it). It is refused as `person-not-joined` too when the person's account link is broken or names a staff
  account; nothing changes, and an Error is logged with the ids only. No key, code or token is returned, logged or audited.
- At most **10 two-factor resets per dealership per hour**, the dealer's administrators and staff together (one counter). Over it: 429
  `rate-limited` with `Retry-After`. A request is counted once the caller and person checks have passed, just before the reset is made:
  a request those checks refuse is not counted; one the limit refuses is counted but never extends the window; one refused afterwards
  because of a broken account link is counted. The limit fails open if Redis is down.
  Staff invitations do not count toward the 20 invitation emails an hour.
- Permission changes reach a signed-in person within 60 seconds (the permission cache; the change also evicts the person's cached
  permissions after it commits). A person **made** an administrator while signed in must reload the page or sign in again before
  "Administration" appears in their menu (the server lets them in within a minute; the page reads who they are once). A person who
  **loses** Administrator finds out at their next action in the administration area. A deactivated person is refused on their next
  request: at once in practice (their cached status is evicted after the change commits), within a minute at most (if that eviction
  fails, the cache's 60 seconds bound it). On a chat page the app shows "You cannot use this page" by itself only while its tab is
  visible (its minute re-read is refused); a hidden tab shows it when the person returns to it. On an administration page they see it at
  their next action or when they return to the tab. The server closes their live chat connections within one re-check interval (`Realtime:RevalidationInterval`,
  60 seconds); that is covered by the server test `NotificationsHubTests.Disabling_a_user_closes_live_connection_within_one_interval`,
  not end to end (in the browser the page closes its own connection as soon as its session ends, so the two cannot be told apart).

**Answers.** 400 `validation-failed` with field messages in `errors` (address, name, unknown store or role, Group Admin given as a role, a
store listed twice, nothing assigned; `administrator` when Administrator is asked for and the dealership has no Group Admin role). A request
that cannot be read at all (a missing or malformed JSON body, or a value of the wrong type) answers 400 `validation-failed` with no `errors`
(413 `payload-too-large`, "The body is too large.", for a body longer than the server accepts), and nothing is changed. 404 for an id that
is not the dealer's (another dealer's person looks exactly like one that does not exist). 409 `person-address-in-use` (with `personId`),
`cannot-change-yourself`, `last-administrator`, `person-not-invitable` (sending an invitation to someone who has joined),
`person-not-joined` (reactivating someone who never joined). 502 `invite-email-failed` (send again: the new invitation stands, its email
failed; when the person's address cannot be decrypted it was not sent and is not counted). 429 over the hourly limit. 503 `service-unavailable` when the dealership's People lock was not granted within 10 seconds, after
three deadlocks in a row, or when the key-encryption key cannot be reached (or, for an invitation, the dealership's address fingerprint
key cannot be used). A reset: 409 `person-not-joined` or `cannot-change-yourself`, 429 over the reset limit. Staff writes also: 409
`tenant-closed` (the dealer is Closed), `person-not-active` (making an Invited or Deactivated person, or a withdrawn invitation, an
administrator), `person-address-in-use` (with no `personId`: it never says who has the address), `conflict` (the dealership has no
administrator role), `person-not-joined` (a reset); 404 for an unknown dealer or person; for `resendInvite`, 409 when the person is no
longer waiting for an invitation and 502 `invite-email-failed`.

**History and audit.** Each change is one History entry in the dealer's words: invited (and as what), invitation sent again, invitation
withdrawn, invited again, name changed, roles changed (before and after per store), made administrator, Administrator switched off,
deactivated, reactivated, two-factor reset ("{actor} reset {name}'s two-factor."), with who did it. Staff changes read the same with
"DealerDynamo staff" as who: "DealerDynamo staff sent {name}'s invitation again", "DealerDynamo staff invited {name} as an
administrator.", "DealerDynamo staff made {name} an administrator.", "DealerDynamo staff reset {name}'s two-factor." Each of the three
staff writes that take a reason records two rows: the dealer's People row, which History shows and which holds no reason, and an `Ops:`
row (`Ops:InviteAdministrator`, `Ops:MakeAdministrator`, `Ops:ResetTwoFactor`) holding the reason and the operator's account id, which
History does not show. A staff re-send is recorded as `Ops:ResendInvite`, with the operator's account id in its data and no reason, which
History shows as "DealerDynamo staff sent {name}'s invitation again". The People History
rows hold ids, role names and the Administrator flag. The ordinary change rows for the person and their roles (written for every audited
record) are not shown in History; for the person they hold only the markers `<set>`, `<changed>` or `<cleared>` for the address, the name
and the sign-in account's subject id, never the values (people data encryption: rows written before it were rewritten so). No token is ever audited. History shows the person's current name.

**Account emails.** Invitations go through the same sender as the staff console's (section 8, "Account emails"): in development to the
mail folder, elsewhere through the platform's own SendGrid account. A two-factor reset and being made an administrator by staff each send
the person a security notice through the same sender: what changed, no link, nobody named, and "If you did not expect this, contact your
dealership's administrator or DealerDynamo straight away." It is sent after the change is committed. If it cannot be sent, the change
stands, the answer says `noticeSent: false` (the screens say the email could not be sent), nothing is retried, and an Error is logged with
the ids and the error type only.

**What is not tested.**

- A real email provider: invitations have only ever been sent to the development mail folder or to a stand-in for SendGrid.
- A live Azure Key Vault behind the encrypted names and addresses (the tests use an offline stand-in).
- A production proxy in front of the API, and more than one API instance (the People lock and the hourly limit are meant to hold across
  instances, through SQL Server and Redis, but this has not been run).
- Three deadlocks in a row answering 503 (the retry itself is tested). An invitation being accepted at the same moment as a People change
  of that person may lose a deadlock too: the acceptance then runs once more from the start, and a second deadlock answers "this link
  has expired or was already used" (the person asks for a new link); both are tested.

**Known gaps.**

- Editing a person has no version check: the page warns when its next read shows that someone else changed the person meanwhile, but
  if two administrators save at about the same time, the last save wins.
- When staff invite an administrator at an address someone at the dealer already has, the console can help only if that person is Active
  (Make administrator) or waiting to join as an administrator (Send invitation again); otherwise staff invite the administrator at
  another address, or make another Active person an administrator, who can then reactivate or invite that person again.
- The dealer's existing administrators are not emailed when staff invite an administrator or make someone one: History is their only
  sign of it.
- The reason and the staff account behind a staff People change can be read only in DealerDynamo's audit records (the `Ops:` rows): no
  console screen shows them.
- Staff invitations ("Invite an administrator" and "Send invitation again") have no hourly limit.
- An administrator who has left stays Active, and an administrator, until one of the dealership's administrators deactivates them: staff
  cannot deactivate anyone.
- A two-factor reset does not change the password and does not clear a sign-in lockout: a person locked out after too many failed
  attempts waits until the 15-minute lockout ends.
- A person who holds the administration permission at every store through a role other than Group Admin (only possible with a custom
  role; there is no role editor) counts as already an administrator: "Make administrator" answers `alreadyAdministrator: true` and does
  not give them Group Admin.
- The dealer's own Administrator checkbox sends the person no notice; only staff making someone an administrator does.

**Names and addresses at rest.** A person's name and address are stored only encrypted under the dealership's own data key, with a
keyed fingerprint of the address for uniqueness ([people-data-encryption.md](people-data-encryption.md)). Staff see what they saw before
(names, never an address). A person whose name cannot be decrypted (a damaged or lost key row) shows as "Name unavailable" in every list,
History included; an email to them is reported as not sent. While the key-encryption key cannot be reached, a request that needs a key
not already cached answers 503 `service-unavailable`; the page header (`/api/me`) shows "Name unavailable" instead of failing, and so does
the staff console's dealer page for the administrators waiting to join. A list that shows names only decrypts the name only, so a person
whose stored address alone is damaged keeps their name there. A "Send again" to a person whose address cannot be decrypted is reported as
not sent and does not count toward the hourly limit. The staff console's lists are in the application's name order (names with a hyphen or an apostrophe can move); the dealer's People page sorts in
the browser.

**Known limits.** One address belongs to one dealership. Roles cannot be created or edited; dealers choose from the ready-made roles. When
a store is added, the existing administrators must be given Group Admin there too (the note below). An administrator cannot reset a
colleague's password (the person uses "Forgot your password?"). A two-factor reset still needs the person to know their password, by
design. There is no self-service two-factor reset, and no tool to reset a staff member's two-factor. An administrator with no other
administrator who can sign in cannot reset their own two-factor: staff do it from "People and access". There are no seat limits.

---

## 5. The staff dealer list

The dealer list shows every dealer with its status, trial end date and the date it was created.

- Search by name (any part of the name, upper or lower case).
- Filter by status.
- Closed dealers are hidden unless you ask for them (or filter by Closed).
- At most 100 dealers per page.
- For texting and for email, each row shows how many of the dealer's stores are live out of the total, and whether the channel uses a
  bring-your-own account.
- If one dealer's figures could not be read, that row says so and the rest of the list is unaffected.

Monthly usage is shown per dealer and per store when you open a dealer, not in the list.

**Changing a contract limit.** On a dealer's Contract limits tab, a change is recorded with a contract reference and a reason, and starts
today or on a future date. A change to a limit that is already in effect (or already scheduled) is applied in one step: the old value ends
exactly when the new one starts, and if anything goes wrong neither part is saved, so a dealer is never left on the default by a half-done
change. If someone else changed the same limit while you were working, nothing is saved: the page says so, keeps what you typed, and asks
you to reload and try again.

**Cancelling a scheduled change** puts back what was there before, in one step. If another value at the same level (the same store,
or the whole group) ends exactly when the cancelled change would have started, that value carries on in its place, under its own
contract reference, until the cancelled change would have ended (or with no end). Otherwise the limit stays as it is from that date:
a store on the whole group's value, the whole group on the default. The panel says which before you confirm. A change that has
already started cannot be cancelled; change the limit instead.

**Changing a setting.** On a dealer's Settings tab you change settings as yourself, never as the dealer, and every change needs a
reason, whether or not the dealer could have changed that setting themselves. Choose "Whole group" or a store at the top. A store's own
value overrides the group's; **Clear back to the group value** removes the store's own value (with a reason), so the store follows the
group value again, or the default when the group has none. Only a store's own value can be cleared: a group value can be changed but
not removed. Texting and email on or off are set for each store only, with no group value: for those the button reads **Clear back
to the default**, and clearing a store's "off" goes back to the default, On (and the channel still sends only while the contract
includes it); the panel says so before you confirm. Clearing is refused when the store would end up with an impossible combination of
quiet hours, for example when the group's "Sending starts" would come after the store's own "Sending ends": change the other value first. If someone else changed the same setting
while you were working, nothing is saved: reload and try again.

**Approved lead sources** (the third-party consent allowlist, see the [CRM operations guide](crm-intake.md#third-party-lead-consent-override)).
To add one, pick it from the dealer's own lead sources, with a reason (the contract reference and the dealer's indemnity
acknowledgement). Lead sources are created when the first lead arrives from them, so a new dealer has none to pick from yet. Removing a
source needs a reason: from then on, texts that rely on consent from that source's leads are refused; consent already recorded is
kept. The list only has an effect while the contract limit "third-party lead consent" is allowed. While it is, the approved names are
part of the texting campaign's registered opt-in wording, so after adding or removing a source, update the campaign text at Twilio to
match.

In the staff console, a Closed dealer's settings and approved lead sources can be looked at but not changed; a Suspended dealer's can be
changed.

---

## 6. Managed and bring-your-own accounts

For each dealer, texting and email are each set up in one of two ways:

- **Managed** (the default). DealerDynamo creates and runs a Twilio subaccount and a SendGrid subuser for the dealer, registers the
  dealer's texting brand and campaign, buys numbers and sets up email on a DealerDynamo subdomain. The steps are in the
  [CRM operations guide](crm-intake.md), section 3A.
- **Bring-your-own.** The dealer already has their own Twilio or SendGrid account and wants to use it. The platform connects to it with the
  dealer's keys and creates as little as possible in it. The dealer's provider bills the dealer.

A contract limit per channel, set by staff for the whole dealer, allows bring-your-own: `sms.dealerOwnedAccount` for texting and
`email.dealerOwnedAccount` for email. It cannot be set for one store only. Staff then create the dealer's connection to their account as a
bring-your-own connection; a connection whose kind does not match the contract limit is refused (`account-mode-mismatch`).

**Once a channel has a connection, the connection decides the mode.** A channel with a bring-your-own connection is bring-your-own; a
channel with only managed connections is managed. The contract limit only decides while the channel has no connection yet. So changing the
contract limit later does not switch a channel that is already set up: for example, a bring-your-own dealer whose contract limit ends keeps
sending through their own account and is still never blocked at the allowance, and turning the limit on for a managed dealer does not stop
the allowance protecting DealerDynamo's costs. Switching a disabled connection back on is refused (`account-mode-mismatch`) if it is of
not the kind the channel now uses.

**Switching a live channel between managed and bring-your-own needs engineering.** It is not supported in this release. If a channel
already has managed onboarding progress, or was connected to a different provider account, connecting a bring-your-own account is refused
(`mode-switch-not-supported`) before anything is changed in the dealer's account. Report it to engineering rather than trying to work
around it.

**Usage and allowances.** Usage is still counted for a bring-your-own channel, and the 80% and 100% warnings still fire if a monthly
allowance is set. But sending is never blocked at the allowance, because the dealer pays the provider directly.

### 6.1 Keys for a bring-your-own account

Staff create the connection with the dealer's Account SID (Twilio) in the staff console. Then the dealer's administrator enters the
keys in the dealer administration area, or staff enter them in the staff console. The dealer never enters the Account SID. Either way:

- **The keys are checked with the provider before they are stored.** If the provider rejects them, nothing is stored, the previous keys
  (if any) stay in force, and the reason code says why.
- **Keys for a different account are refused.** Once keys for one account have been accepted, keys for another account are refused
  (`account-changed`).
- **After the first keys are accepted**, staff switch the connection on (to Active). It is not used until then.

**Twilio keys:**

- The **Auth Token** is always required. Twilio signs the messages it sends us with the Auth Token, so the platform needs it even when an
  API key is given. The keys are checked against the Account SID saved on the connection (`twilio-account-mismatch` otherwise).
- After a new Auth Token is accepted, the previous one is still used for 24 hours, but only to check the signatures of webhooks Twilio sent
  with it (incoming texts and delivery reports). Sending uses the new keys at once.
- An **API key pair** (key SID and secret) is optional. If given, the platform uses it for everything it does in the dealer's account.
  Use a Standard API key, or leave the key pair out and give only the Auth Token. When keys are entered, the platform checks that they can
  read the account's phone numbers and its messaging services, using the same keys it will use later (the key pair if given, otherwise the
  Auth Token). A key that cannot read the messaging services is refused at once: `twilio-key-scope-missing` if Twilio says the permission is
  missing, or `twilio-auth-failed` if Twilio answers as it does for a wrong key. Permission to send texts cannot be checked without sending
  one, so a Restricted key without it is accepted and then fails when texting starts. The same happens if the dealer narrows a key's
  permissions later.

**SendGrid key:** an API key with at least these permissions, and preferably only these:

| Permission | Why |
|---|---|
| `mail.send` | to send email |
| `user.username.read` | to tell which SendGrid account the key belongs to |
| `user.webhooks.event.settings.read` | to read the account's event webhooks |
| `user.webhooks.event.settings.update` | to set up and sign our event webhook |
| `whitelabel.read` | to look up the dealer's sending domain |
| `whitelabel.create` | to set up the dealer's sending domain |
| `whitelabel.update` | to verify the dealer's sending domain |
| `suppression.bounces.delete` | to lift a bounce when staff clear an address |

A key missing any of these is refused (`sendgrid-scope-missing`).

**SendGrid accounts in the EU region are not supported in this release.** Before you start, ask the dealer whether their SendGrid
account is in the EU region, and stop if it is. The code `sendgrid-region-not-supported` appears only if the connection was created with
the EU region setting. Key checks always go to SendGrid's global service, so an EU key will most likely be refused first as
`sendgrid-auth-failed`.

### 6.2 Bring-your-own Twilio

**What the dealer must already have in Twilio.** The platform does not register anything or buy anything in the dealer's account. Before
you start, the dealer must have:

- a registered brand and an **approved** campaign (10DLC);
- a messaging service linked to that campaign;
- their texting numbers in that messaging service.

If something is missing, the dealer must do it in Twilio first.

**The steps:**

1. Set the contract limit `sms.dealerOwnedAccount` to true, along with texting itself and the allowances.
2. Create the dealer's bring-your-own texting connection with their Account SID. If the dealer's account has Twilio's built-in STOP replies
   switched on (it usually does), set the "provider handles STOP replies" setting (`providerHandlesStopReply`) on this connection now
   (it can also be changed later): see "Duplicate STOP confirmations" below.
3. The dealer (or staff) enters the keys. Once they are accepted, switch the connection on.
4. Look at the list of the dealer's messaging services. For each one it shows the campaign and whether it is approved, its numbers, and
   where its webhook addresses currently point (the host name only).
5. Connect the chosen messaging service. The platform checks it, then changes **only the two webhook addresses** on that service: the one
   for incoming texts and the one for delivery results. Nothing else in the dealer's account is changed. The texting registration steps are
   then marked done.
6. Assign the dealer's numbers to stores, one at a time. Each number must be in the connected messaging service, and a store may have only
   as many numbers as its contract allows. The list of messaging services shows, for each number, which of this dealer's stores already
   uses it.
7. Mark the STOP handling step done (see below), send the test text for each store, and mark each store live, as for a managed dealer.

**The webhook-replacement warning.** If the messaging service's webhook addresses currently point somewhere else (for example to another
system the dealer uses), connecting it would replace them. The platform refuses (`webhooks-would-be-replaced`) and names the other host.
Tell the dealer that the other system will stop receiving those texts and delivery results. Only once the dealer agrees, connect again and
confirm the replacement.

The same warning appears when the addresses already point to DealerDynamo but belong to a different DealerDynamo connection, for example
another dealer or another group of stores that holds keys to the same Twilio account. The warning then names DealerDynamo's own host and
nothing about the other connection. Find out which connection uses the service before you confirm: confirming moves that service's incoming
texts and STOP replies away from the other connection.

**What the platform refuses:**

- a service whose campaign is not approved (`campaign-not-approved`), or that has no numbers (`no-numbers`);
- a service set to use each number's own incoming-text webhook instead of the service's (`inbound-webhook-on-number`): the dealer must
  switch that off in Twilio;
- a service that delivers incoming texts by a method other than POST (`inbound-method-not-post`): the dealer must change it to POST in Twilio;
- a different messaging service once one is connected (`service-already-adopted`). Connecting the same service again is safe. A messaging
  service the dealer deleted and created again counts as a different service, and so does a replacement connection for the same numbers:
  neither can be connected without engineering;
- a messaging service that was set up in managed mode (`mode-switch-not-supported`, see section 6).

**If the dealer later changes things in Twilio.** The platform checks the connected service every 15 minutes. If the dealer changes its
webhook addresses, turns on per-number webhooks or deletes the service, texting at that dealer is taken out of live (`webhooks-changed` or
`adopted-service-missing`). To repair it, connect the same messaging service again (confirming the replacement if the addresses now point
elsewhere). If the change was per-number webhooks being switched on, connecting again is refused (`inbound-webhook-on-number`) until the
dealer switches that off in Twilio. If the campaign loses its approval, the platform shows `campaign-not-approved` on the campaign step but
does not take texting out of live; it clears by itself when the campaign is approved again.

**If the dealer's keys stop working.** The regular check also confirms that the stored keys still work, including the Auth Token when an
API key pair is used for everything else (Twilio signs incoming texts and delivery results with the Auth Token, so a changed token would
otherwise go unnoticed while texts still send, and STOP replies would not be recorded). If Twilio refuses them, the connection is marked
`twilio-auth-failed` and texting at that dealer stops; the connected messaging service stays connected. As soon as the dealer (or staff)
enters working keys, the connection is switched back on and texting resumes; the warning on the onboarding step clears at the next check,
within 15 minutes. There is no need to connect the service again. If Twilio only refuses the key permission to read the service during
the check, texting stays live and the step shows `twilio-forbidden` until a later check succeeds.

**Duplicate STOP confirmations.** A dealer's own Twilio account usually has Twilio's built-in STOP replies switched on. Twilio then answers
a customer's STOP itself, and the platform would send its own confirmation too, so the customer gets two. To prevent this, set the
"provider handles STOP replies" setting on the dealer's texting connection. The platform still records every opt-out; it just does not
send its own confirmation. You can choose it when you create the connection, and change it later on the existing connection, for a
managed or a bring-your-own texting connection alike (not while the connection is switched off). A change needs a reason, which is
recorded with your name and the old and new setting. The next STOP confirmation follows the new setting. Check it before you mark the STOP
handling step done, and again whenever the dealer switches Twilio's STOP replies on or off.

Set it only if the dealer's account really has Twilio's STOP replies switched on. If you set it on an account without them, **the
customer gets no confirmation at all**: Twilio sends none and the platform sends none. If you leave it off on an account with them, the
platform still sends its own confirmation to Twilio. What happens next is Twilio's choice and has not been checked yet (section 8): either
Twilio delivers it and the customer gets two confirmations, or Twilio refuses it because the customer has just opted out at Twilio
(Twilio error 21610), and the platform records our confirmation as not sent, without trying again. The opt-out is recorded either way.

### 6.3 Bring-your-own SendGrid

**The steps:**

1. Set the contract limit `email.dealerOwnedAccount` to true, along with email itself and the allowances.
2. Create the dealer's bring-your-own email connection.
3. The dealer (or staff) enters the API key. Once it is accepted, switch the connection on.
4. Connect the account. The platform adds its own **signed event webhook** (the address SendGrid uses to tell us about deliveries,
   bounces, unsubscribes and spam reports). The dealer's other webhooks are not touched.
   - If the dealer's SendGrid plan allows only one event webhook and it is already used by another system, the platform refuses
     (`webhooks-would-be-replaced`) and names the other host. Tell the dealer that the other system will stop receiving those events.
     Only once the dealer agrees, connect again and confirm the replacement. The staff console asks for that confirmation itself, naming
     the hosts the refusal found. Confirming replaces the account's only webhook as it is at that moment: if the dealer changed it in the
     meantime, that one is replaced instead.
   - If the plan allows several webhooks and all are in use, the platform refuses (`webhook-limit-reached`). It never chooses which of the
     dealer's webhooks to remove: the dealer must remove one, then you connect again.
   - If the webhook the platform set up now points to DealerDynamo but belongs to a different DealerDynamo connection (another dealer
     holding a key to the same SendGrid account), the platform refuses (`webhooks-would-be-replaced`) and names only DealerDynamo's own
     host. Find out which connection uses it before you confirm.
   - If the dealer's email was set up in managed mode, or was connected to a different SendGrid account before, connecting is refused
     (`mode-switch-not-supported`) before anything is changed in the dealer's account. That needs engineering (section 6).
5. Set up the dealer's own sending domain, for the whole group or for a store. The platform gives you the DNS records the dealer must
   publish for that domain. The records can be shown again at any time; each says whether SendGrid found it the last time it checked
   the domain. Showing them changes nothing in onboarding and records no provisioning action; for a bring-your-own account, reading the
   dealer's key to ask SendGrid is recorded as any key read is. Verify it once the dealer has published them and a DMARC record (a DNS
   record that tells mail servers how to treat mail that fails authentication), as in the managed own-domain steps. See "The DMARC
   record" below.
6. Send the test email, then sign off email for the group.

**Email is sent only from the dealer's own domain.** There is no DealerDynamo subdomain in bring-your-own mode.

**The DMARC record.** A domain is verified only when SendGrid finds its records **and** the domain has a DMARC record. The dealer
publishes a TXT record at `_dmarc.` followed by the domain (for example `_dmarc.dealer.example.com`). The minimum accepted is:

```
v=DMARC1; p=none
```

There must be exactly one DMARC record at that name (two or more count as none), on that exact domain (a record on a parent domain does
not count). A stricter policy the dealer already has (`p=quarantine` or `p=reject`) is fine. The same applies to an own domain of a
managed dealer. In managed mode a verified own domain starts sending at once: the store (or every store without a domain of its own)
sends from it as soon as the check succeeds, even before the test email and sign-off.

**When a store is live for email.** A store sends email only when **all** of these are true:

- the dealer's SendGrid account is connected;
- the store has a verified domain of its own, or the group has one (which covers every store);
- the test email has been delivered;
- staff have signed off email for the group.

**The steps cannot be done out of order.** Setting up a domain or sending the test email before the account is connected is refused
(`sendgrid-not-connected`). Sending the test email for a store without a verified domain, or signing off before any domain is verified, is
refused (`own-domain-required`).

**If the dealer later changes things in SendGrid.** The platform checks its webhook every 15 minutes. If the webhook is changed, removed or
its signing turned off, email is taken out of live (`webhooks-changed`): connect the account again to repair it. If the key stops working,
email stops (`sendgrid-auth-failed`) until the dealer enters a working key. If the key is refused permission to read the webhook,
email stays live and the step shows `sendgrid-forbidden` until the key's permissions are fixed.

---

## 7. Reason codes

These are the codes you may see for the features in this guide. Codes from managed onboarding and sending are in the
[CRM operations guide](crm-intake.md).

| Code | What it means | What to do |
|---|---|---|
| `tenant-inactive` | The dealer is Suspended or Closed, so the message was not sent. A Closed dealer's remaining campaign recipients are also recorded as skipped with this code. | Nothing, unless the dealer should be live: then check the status. Messages marked with this code are not sent later (campaign recipients of a Suspended dealer are). |
| `tenant-closed` | The dealer is Closed. Its status cannot be changed and no session can be started or renewed for it. A request made in an open session is refused with this code once the dealer is closed. A lead that was being processed at the moment the dealer was closed is also set aside with this code. | None: closing is final. |
| `impersonation-expired` | Two different refusals. Renewing a session that has ended, has expired or has reached 8 hours answers **409** with problem type `impersonation-expired` and no `reasonCode`. A request made in your own session after it expired answers **403** `forbidden` with `reasonCode` `impersonation-expired`. | Start a new session, with a reason. |
| `impersonation-ended` | A request made in your session was refused because the session has been ended, by you or by another staff member. | Start a new session, with a reason. |
| `impersonation-invalid` | A request was refused because the session it named is not one of your sessions for this dealer: it is unknown, it belongs to another staff member or another dealer, or it has not started yet. | Use your own session for this dealer, or start one. |
| `account-mode-dealer-owned` | A managed step (creating a subaccount or subuser, registering a brand or campaign, creating a messaging service, buying a number, setting up the DealerDynamo email subdomain) was run for a channel in bring-your-own mode. | Use the bring-your-own steps (section 6). |
| `account-mode-mismatch` | The connection's kind (managed or bring-your-own) does not match the dealer's contract limit for that channel, or a connection of the other kind is still in use. Also when switching a disabled connection back on while the channel now uses the other kind. | Check the contract limit and the channel's connections. Switching a live channel between modes needs engineering. |
| `mode-switch-not-supported` | Connecting a bring-your-own account was refused because the channel already has managed onboarding progress, or was connected to a different provider account before. Nothing was changed in the dealer's account. | Report it to engineering: switching a live channel between modes, or to another provider account, needs engineering in this release. |
| `account-changed` | The keys belong to a different provider account than the one already connected. Nothing was stored. | Ask the dealer for keys to the connected account. Moving a dealer to another account is not supported in this release. |
| `dealer-owned-needs-verification` | Keys for a bring-your-own account were sent through the route for managed accounts, which does not check them with the provider. | Enter the keys through the bring-your-own route. If you see this in normal use, report it to engineering. |
| `not-dealer-owned` | A bring-your-own action was tried on a channel or connection that is managed. | Check the contract limit and the connection. |
| `connection-disabled` | A setting (such as "provider handles STOP replies") was changed on a connection that is switched off. Nothing was changed. | Switch the connection on first, or change the connection that replaced it. |
| `dealer-connection-missing` | The dealer has no bring-your-own connection for this channel yet. | Create it (section 6.2 or 6.3, step 2). |
| `dealer-keys-not-verified` | The dealer's keys have not been entered and accepted yet. | Have the dealer enter the keys. |
| `twilio-auth-failed` | Twilio did not accept the keys: a wrong Account SID or Auth Token, a key pair of another account, or a Restricted API key without the permissions it needs. Seen on the connection or an onboarding step after connecting, it means the stored keys (or the Auth Token alone) stopped working, and texting at that dealer stops. | Ask the dealer for the current Auth Token, or a Standard API key. Texting resumes as soon as working keys are accepted. |
| `twilio-forbidden` | Twilio refused the key permission to read the connected messaging service during the regular check. Texting stays live. | Ask the dealer to check the key's permissions. It clears by itself on the next good check. |
| `twilio-account-not-active` | The dealer's Twilio account is suspended or closed at Twilio. | The dealer must reactivate it with Twilio, then enter the keys again. |
| `twilio-account-mismatch` | Twilio answered for a different account than the Account SID on the connection. | Check the Account SID saved on the connection against the dealer's Twilio console, and that the dealer copied the Auth Token of that same account. |
| `twilio-key-scope-missing` | Twilio refused the keys permission to read the account's phone numbers or its messaging services. Nothing was stored. | Ask for a Standard API key. |
| `sendgrid-auth-failed` | SendGrid did not accept the API key. Seen after connecting, it means the stored key stopped working and email at that dealer stops. | Ask the dealer for a working key with the permissions in section 6.1. |
| `sendgrid-scope-missing` | The SendGrid key is missing one of the required permissions. | Ask for a key with at least the permissions in section 6.1, and preferably only those. |
| `sendgrid-forbidden` | SendGrid refused the key permission to read our webhook during the regular check. Email stays live. | Ask the dealer to restore the key's permissions. It clears by itself on the next good check. |
| `sendgrid-region-not-supported` | The dealer's connection was created with the EU region setting. (An EU key usually shows first as `sendgrid-auth-failed`.) | Not supported in this release. Ask about the region before starting. |
| `sendgrid-not-connected` | A domain or test-email step was tried before the dealer's SendGrid account was connected. | Connect the account first (section 6.3, step 4). |
| `sendgrid-webhook-create-forbidden` | SendGrid refused to let the key add our event webhook. Nothing was changed. | Ask the dealer to check the key's permissions with SendGrid, then connect again. |
| `sendgrid-suppression-forbidden` | After a customer opted back in to email, SendGrid refused to let the key lift the customer's unsubscribe. The task is set aside for engineering after a few tries. | Report it to engineering. The customer's email may stay blocked at SendGrid until it is lifted. |
| `provider-unreachable` | The provider could not be reached to check the keys. Nothing was stored; the previous keys stay in force. | Try again in a few minutes. |
| `campaign-not-approved` | The messaging service's texting campaign is not approved. When connecting, the service is refused. On a connected service, texting stays live and this clears when the campaign is approved again. | The dealer must get the campaign approved in Twilio. |
| `no-numbers` | The messaging service has no phone numbers. | The dealer must add their numbers to the service in Twilio. |
| `service-not-found` | The messaging service was not found in the dealer's Twilio account. | Check the service with the dealer, and refresh the list. |
| `webhooks-would-be-replaced` | Connecting would replace webhook addresses that point to another system (Twilio messaging service, or a SendGrid plan with room for only one webhook), or to a different DealerDynamo connection (then the named host is DealerDynamo's own). Nothing was changed. | Tell the dealer what will stop working, or find out which DealerDynamo connection uses it. Once that is agreed, connect again and confirm the replacement. |
| `webhooks-changed` | Someone changed or removed our webhook in the dealer's account. That channel is no longer live at the dealer. | Connect the same messaging service (Twilio) or the account (SendGrid) again. |
| `webhook-limit-reached` | The dealer's SendGrid plan has no free event webhook slot. Nothing was changed. | The dealer removes one of their webhooks, then you connect again. |
| `adopted-service-missing` | The connected messaging service no longer exists in the dealer's Twilio account. Texting is no longer live. | Find out what happened with the dealer. The service cannot be swapped for another in this release. |
| `service-already-adopted` | A different messaging service is already connected for this dealer. A service the dealer deleted and created again, or a replacement connection for the same numbers, also counts as different. | Needs engineering in this release. Connecting the same service again is fine. |
| `inbound-webhook-on-number` | The messaging service is set to use each number's own incoming-text webhook. | The dealer switches that setting off in Twilio, then you connect again. |
| `inbound-method-not-post` | The messaging service delivers incoming texts by a method other than POST. | The dealer changes it to POST in Twilio, then you connect again. |
| `number-not-in-service` | The number is not in the connected messaging service. | The dealer adds it to the service in Twilio, or you choose another number. |
| `number-assigned-to-another-rooftop` | The number is already assigned to another store. | Choose another number for this store. |
| `number-already-assigned` | The number is already in use as an incoming address, by another store or by another dealer. | Release or reassign that address, then try again. If no store of this dealer has it, report it to engineering. |
| `numbers-per-rooftop-exceeded` | The store already has as many numbers as its contract allows. | Raise the store's number limit first, if the contract allows. |
| `own-domain-required` | A test email was tried for a store with no verified domain of its own or the group's, or email sign-off was tried before any domain was verified. | Verify the dealer's domain first. |
| `channel-not-live` | The store cannot send on this channel yet: its onboarding is not finished. For bring-your-own email, see "When a store is live for email" (section 6.3). | Finish the remaining steps for that store. |
| `provider-outcome-unknown` | The provider did not answer clearly whether a change was made. | Run the same step again: it checks before it changes anything. |
| `provider-unavailable` | The provider is temporarily unavailable. | Try again later. |

---

## 8. Before go-live

The bring-your-own features have only been tested against stand-ins for Twilio and SendGrid. Before the first bring-your-own dealer goes
live, check these with real provider accounts (some items need only a test dealer):

- [ ] **Key checks.** How Twilio and SendGrid really answer the key checks: a good key, a wrong key, a key of another account, a Twilio
      Restricted key without phone-number access or without messaging-service access, and a SendGrid key missing a permission.
- [ ] **Twilio Restricted keys, 401 or 403.** Whether real Twilio answers a Restricted key that lacks a permission with "not allowed"
      (shown as `twilio-key-scope-missing` or `twilio-forbidden`) or as a wrong key (`twilio-auth-failed`).
- [ ] **Twilio messaging services.** That the way the platform lists a dealer's messaging services, campaigns and numbers, and the way it
      changes the two webhook addresses on a service, match Twilio's real responses.
- [ ] **SendGrid event webhooks.** That SendGrid's accounts with several event webhooks work as expected: listing them, adding one,
      signing it, and telling a one-webhook plan from a several-webhook plan.
- [ ] **SendGrid webhook permission.** Which key permission, if any, SendGrid requires to add an event webhook.
- [ ] **SendGrid global unsubscribes.** Whether an API key can remove a customer from SendGrid's global unsubscribe list at all.
- [ ] **Twilio Restricted keys.** Which permissions a Restricted API key needs for everything the platform does (reading phone numbers,
      reading and changing messaging services, sending texts), so the guide can name them.
- [ ] **EU SendGrid keys.** How an EU-region SendGrid key is answered by the key check (most likely as `sendgrid-auth-failed`).
- [ ] **Twilio's STOP handling and our confirmation.** Whether Twilio blocks the platform's STOP confirmation (Twilio error 21610) when the
      dealer's account has its own STOP replies switched on, rather than delivering a second text. Section 6.2, the
      [CRM operations guide](crm-intake.md#twilio-disabling-the-default-stop-handling-support-request) and the console all say "two
      confirmations, or ours is refused"; once this is checked, say which. Either way, setting "provider handles STOP replies" on an
      account without Twilio's STOP replies means the customer gets no confirmation.
- [ ] **SendGrid sender identity.** Whether SendGrid refuses a message whose From address is not an authenticated identity (a verified
      domain or sender) of the sending account.
- [ ] **Suspension and follow-ups.** Follow-up sequence steps and appointment reminders during a suspension now have automated tests
      against stand-ins. Suspend a test dealer with a running sequence and a due reminder, and confirm both behave as section 1 says
      (including the reminder being recorded as sent).
- [ ] **STOP and unsubscribe while Suspended, end to end.** Through the real signed routes from Twilio and SendGrid, and a real unsubscribe
      link: a STOP, an unsubscribe event and an unsubscribe link while a test dealer is Suspended, each recorded (and the STOP confirmed).
- [ ] **Two Workers releasing at once.** With two Workers running, reactivate a test dealer with held leads and held texts from a new
      number, and confirm each lead appears exactly once, in arrival order, with one customer per new number.
- [ ] **Account emails.** Invitations (from the staff console and from a dealer's People page), password resets and security notices (a
      two-factor reset, being made an administrator by staff) are sent through the platform's own SendGrid account. Set
      `Account:Email:Provider` to `SendGrid`, `Account:Email:FromAddress` to an address on a domain that account has authenticated,
      and `Account:Email:ApiKey` (Key Vault or environment, `Account__Email__ApiKey`) to a key with the **Mail Send** permission only, not
      the parent key. Optional: `Account:Email:FromName` (default `DealerDynamo`) and `Account:Email:Region` (`Global` or `Eu`, default
      `Global`). Without these the API refuses to start outside Development. The sender has only been tested against a stand-in for
      SendGrid: send a real invitation and a real password reset to a test mailbox, and check that the link in each opens the right page
      and that it was not rewritten or added to (the platform turns click, open, subscription and Google Analytics tracking off for these
      messages). If SendGrid refuses or does not answer within 10 seconds, the invitation is kept and the console says the email was not
      sent; send it again (on People: "Send again"). Password resets are sent in the background, so the answer to "Forgot password" never
      waits on SendGrid. What that means in operation:
        - The reset queue is in memory, one per API instance, and holds 500 emails; when it is full, a new reset is dropped and an error is
          logged. One worker sends them one at a time, each with SendGrid's 10-second timeout, so a provider outage delays every reset behind
          it (and fills the queue). A reset that fails is only logged (with the error type). A crash loses whatever is queued; a stop loses what is
          still queued after its 5 seconds of sending. The person asks again.
        - The API checks at start-up only that a key is present and is a single word: a wrong or revoked key passes and shows only at the first
          send (as the not-sent lines below).
        - Alert on these log lines (their message templates, as in the code):
          - `An account email of kind {Kind} was dropped: the send queue is full.` (Error)
          - `A queued account email of kind {Kind} was not sent ({ErrorType}).` (Error)
          - `The account email queue stopped unexpectedly: queued account emails are no longer sent until the API restarts.` (Critical:
            restart the API)
          - `The invitation email of user {UserId} in tenant {TenantId} was not sent ({ErrorType})` (Error)
          - `The {Notice} security notice of user {UserId} in tenant {TenantId} was not sent ({ErrorType})` (Error; the change stands and
            the screen said the email could not be sent)
          - `Account email of kind {Kind} was not sent ({Code}, {ExceptionType}).` (Warning, from the
            SendGrid sender; a code of `sendgrid-http-401` or `sendgrid-http-403` means the key is wrong, revoked or lacks Mail Send)
          - `An account email of kind {Kind} was dropped: the API is shutting down.` (Warning, expected around a deploy)
        - A dealer who keeps seeing "the email could not be sent" is told (in their guide) to contact DealerDynamo: look for the lines above.
- [ ] **Read committed snapshot must be on.** The production database must have "read committed snapshot" switched on (`SELECT
      is_read_committed_snapshot_on FROM sys.databases WHERE name = DB_NAME()` answers 1). If it is off, a status change can wait (up to
      the database command timeout) behind a lead that is being processed at that moment, and a user's chat send and their own unread
      counts can deadlock each other (chat runs a deadlock victim again, up to three times, but that is a fallback, not the plan). The
      migrator does not switch it on.
- [ ] **Chat: WebSockets through the proxy.** The proxy in front of the API must pass WebSockets on `/hubs/notifications` and
      `/hubs/staff`: an HTTP/2 extended CONNECT (what browsers use over HTTP/2) or an HTTP/1.1 Upgrade.
- [ ] **Chat: the origin check.** The hubs accept a handshake only from the app's own origin (9.3). Behind a proxy, either the proxy
      passes the browser's `Host` header and the forwarded-headers settings (`Hosting:KnownProxies` or `Hosting:KnownNetworks`) let its
      `X-Forwarded-Proto` through, or `Realtime:AllowedOrigins` names the app's public origin. Otherwise every handshake answers 403 and
      chat shows "Reconnecting" for good (messages still send and appear on the next read, but nothing is live).
- [ ] **Chat: idle timeouts.** The proxy's and any load balancer's idle timeout for a WebSocket must be well above SignalR's 15-second
      keep-alive (a minute or more), or connections drop and reconnect over and over.
- [ ] **Chat: after a deploy.** A page loaded before a deploy may show "Reconnecting" until it is reloaded (its live connection code is
      a file the new build no longer has). Expect a few such reports after each deploy; a reload ends it.
- [ ] **Chat: not tested behind a proxy or with more than one API instance.** Chat has been tested with one API instance reached
      directly (and through the dev server's proxy). Behind a production proxy, and with two or more API instances sharing the Redis
      backplane, it has not been tested. Check both on a staging stack before go-live.

---

## 9. Chat

Chat has two parts: the **support conversation** between each dealership and DealerDynamo (one per dealership, shared by all staff), and
**one-to-one conversations between the users of a dealership**, with a status. Staff take part in the first only. How staff use it is in
the [dealer chat guide](chat.md); what the dealer sees is in the [dealer administration guide](dealer-admin.md), under "Chat".

A dealership's administrators add people on the People page (section 4.1); each person appears in their colleagues' chat once they have
accepted their invitation. Until anyone has, the Colleagues page says "Nobody else at your dealership can chat yet". The end-to-end
suite (`people.spec.ts`) invites a colleague, has them accept, and runs a colleague conversation in both directions without a reload;
it then deactivates the colleague, whose next request is refused and whose chat page ends on the access-denied page by itself within
about a minute, with no live connection left open, while the administrator can still read the conversation but not write in it. That
the server itself closes a deactivated person's live connection within one re-check interval is proven by the server test
`NotificationsHubTests.Disabling_a_user_closes_live_connection_within_one_interval` (9.3), not end to end.

### 9.1 Who can use what

- **The support conversation, dealer side:** users holding the permission `chat.support` ("Chat with DealerDynamo support"). It is in the
  Group Admin and General Manager role templates and was given to each existing dealership's roles made from them. Without it,
  `GET /api/chat/support` answers 403, and a support conversation's id on the other chat routes answers 404, as if it did not exist.
  Permissions are cached for up to 60 seconds, so a user whose `chat.support` is removed can still read and write in support for up to
  a minute (and their live connection keeps its support nudges until it reconnects, 9.3).
- **The support conversation, staff side:** every staff member, through `/ops` (operator sign-in with two-factor). There is no staff
  route to a dealership's own conversations.
- **Conversations between colleagues:** any two Active users of the same dealership, whatever their stores or roles; no permission. A
  conversation with a user who is no longer Active stays readable and in the list (marked no longer active, never shown as online), and
  a message to them is refused 409 with `reasonCode` `chat-user-disabled`.
- **Never across dealerships:** a conversation, user or message id of another dealership answers 404 `not-found`, exactly as one that
  does not exist.
- **Never while viewing as a dealer:** every `/api/chat` route requires a dealership user's own session and refuses the view-as headers;
  the staff connection refuses them too. No chat route is on the view-as write list.

### 9.2 Endpoints

For dealership users (`/api/chat`):

| Request | Operation | What it does |
|---|---|---|
| `GET /api/chat/summary` | `getChatSummary` | Unread totals: colleagues, and support (`null` when the user may not use support). |
| `GET /api/chat/colleagues` | `listChatColleagues` | The other users of the dealership with status, conversation id, unread count and last message time. |
| `PUT /api/chat/direct/{userId}` | `openDirectThread` | Finds or creates the conversation with a colleague. Oneself, an unknown user or another dealership's user: 404; a user who is not Active: 409 `chat-user-disabled`. |
| `GET /api/chat/support` | `openSupportThread` | Finds or creates the dealership's support conversation. Needs `chat.support`. |
| `GET /api/chat/threads/{id}/messages?before=&after=&take=` | `listChatMessages` | A page of messages by sequence: the newest 50 by default (at most 100); `before` for earlier ones, `after` to catch up. |
| `POST /api/chat/threads/{id}/messages` | `sendChatMessage` | Sends `{ clientMessageId, body }`. 201 for a new message; the same client id again returns the stored message (200). |
| `PUT /api/chat/threads/{id}/read` | `markChatRead` | Marks read up to a sequence (the latest when none is given). Never moves backwards. |
| `PUT /api/chat/presence` | `setChatPresence` | The status heartbeat: `active` or `away`. |
| `DELETE /api/chat/presence` | `clearChatPresence` | Clears the status (sign-out). |

For staff (`/ops`):

| Request | Operation | What it does |
|---|---|---|
| `GET /ops/chat/inbox` | `opsListChatInbox` | Every dealership with a support conversation (name, status, last message time, waiting since) and the number waiting. |
| `GET /ops/tenants/{id}/chat/messages?before=&after=&take=` | `opsListChatMessages` | A page of that dealership's support conversation, with each staff message's sign-in address and whether it is the caller's, and whether the dealer is Closed. |
| `POST /ops/tenants/{id}/chat/messages` | `opsSendChatMessage` | Replies, or starts the conversation (creating it if needed). Refused 409 `tenant-closed` for a Closed dealer. |

Dealers never receive a staff identity: every staff message reaches them as "DealerDynamo support".

### 9.3 Live updates: the two hubs

Messages are sent and read only through the requests above. The realtime connections only **nudge**: they carry identifiers and a
sequence number, never text or names, and the page then reads through the API. A lost nudge costs a delay, never a message: the web app
reads chat again whenever its connection comes back, when the tab regains focus, and after each send.

- **`/hubs/notifications`, dealership users.** On connect a connection joins its dealership, its user and, only if the user holds
  `chat.support` (read once at connect, within 5 seconds), its dealership's support group. Staff are refused. Because the permission is
  read only at connect, giving or removing `chat.support` changes the live support nudges from the user's next connection only; and if
  that read fails or takes more than 5 seconds, the connection gets no support nudges until it reconnects. The conversation itself is
  always read through the permission-checked API, and the unread counts and the staff inbox are read again every minute while the page
  is visible, so a missed nudge shows within about a minute (or at once when the tab regains focus or the connection comes back).
- **`/hubs/staff`, staff only.** One group for all staff. Dealership users and the view-as header are refused before the connection
  starts.
- Both: WebSockets only, the same-origin check (`Realtime:AllowedOrigins`; empty means the page's own origin), a full sign-in with
  two-factor, closed when the sign-in cookie expires.
- **Antiforgery.** Over HTTP/2 a browser opens a WebSocket with an extended CONNECT instead of a GET, and a WebSocket handshake never
  carries an antiforgery token. So the antiforgery check skips exactly that: a WebSocket CONNECT on the connection endpoint of either
  hub (not their negotiate routes, nothing else). The handshake is protected instead by the origin check, which refuses any origin but
  the app's own on every `/hubs` path, whatever the method, before sign-in is even looked at. The exemption is for the exact paths: a
  handshake to `/hubs/notifications/` (with a trailing slash) is refused 400 over HTTP/2 but connects over HTTP/1.1. The web app never
  adds the slash, and the difference fails closed.

The nudges, all as `chat(type, payload)`:

| Type | Payload | Sent to |
|---|---|---|
| `message` | `{ threadId, seq }` | A conversation between colleagues: its two users. The support conversation: the dealership's support group. |
| `presence` | `{ userId }` | A colleague's status changed: every connection of the dealership. |
| `support` | `{ tenantId, seq }` | A support message from either side: every staff connection. |

A nudge that cannot be sent is logged (without content) and dropped; a send never waits more than a second for it.

**Re-checks.** Every minute (`Realtime:RevalidationInterval`) each connection checks that its account still exists and its security
stamp is unchanged; a dealership connection also that its user and dealership are still active; a staff connection also that the
account is still staff with two-factor on. A connection that fails a check is closed. When a check cannot be completed (for example the
identity database is unreachable), a dealership connection stays open, while a staff connection is closed after three such checks in a
row.

### 9.4 Status (Online, Away, Offline)

Held only in Redis, never in the database. The web app sends a heartbeat when chat or the administration area opens, every 60 seconds
while it is open, and at once (but at most every 10 seconds) when its state changes: `active`, or `away` after 5 minutes without use or
while the tab is hidden. Sign-out clears it. A user is **Online** while their last `active` heartbeat is under 75 seconds old, **Away**
while any heartbeat is under 150 seconds old, and **Offline** after that. So the server counts a user Away up to about 75 seconds after
their app turned `away`, and one who closes the app Offline about two and a half minutes later. A change is pushed to the dealership on
the first heartbeat, on a return to active and on sign-out. Going Away happens by the clock (the last `active` heartbeat growing old)
and is not pushed, nor is going Offline by silence: open colleague lists re-read every 60 seconds, so a colleague sees Away about 15 to
135 seconds after the app turned `away` (the tab hidden, or 5 minutes without use). A heartbeat stamped in the future (a clock error)
counts as now. Redis removes a user's entry 10 minutes after their last heartbeat.
Staff have no status.

### 9.5 Limits

- A message is plain text, 1 to 4,000 characters after trimming, with at least one visible character. Messages are never changed or
  deleted, by anyone, and are kept for as long as the dealer's data is.
- **30 new messages a minute** per dealership user, and per staff member across all dealers. More are refused 429 `rate-limited` with
  `Retry-After`. Sending a client id again (a retry or a double press) returns the stored message and is not counted.
- **30 status heartbeats a minute** per user (one a minute is normal); clearing the status is not limited.
- The limiter fails open: while Redis is down, nothing is limited.

### 9.6 What is and is not recorded

- **Recorded:** each staff message writes an audit entry `Ops:ChatMessage` in the same transaction: which staff member (by account),
  which conversation and which sequence number. Never the text. It is not shown in the dealer's History.
- **Not recorded in the audit log:** dealership users' messages (the stored message itself is the record: who, when, what), reads and
  read markers, status, and opening a conversation.
- **Never logged anywhere:** message text. It is not in the audit log, the application logs, an error answer or a nudge.

