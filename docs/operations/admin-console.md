# Dealer accounts, viewing as a dealer and bring-your-own provider accounts: staff guide

This guide is for DealerDynamo staff who onboard and support dealers. It explains what each account status does, how to suspend,
reactivate and close a dealer, how to view and change things as a dealer, what the dealer administration area and the staff dealer list
show, and how to connect a dealer who brings their own Twilio or SendGrid account. It ends with every reason code you may see, what it
means and what to do, and a list of what still has to be checked against real provider accounts before the first dealer goes live.

The staff console and dealer administration screens are being built next. This guide describes what you can do and what happens, not
where to click. The technical setup (settings, lead intake, provider webhooks, the managed onboarding steps) is in the
[CRM operations guide](crm-intake.md).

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
| Keys | The credentials that let the platform use a provider account: for Twilio an Account SID and Auth Token, for SendGrid an API key. |
| Webhook address | A web address a provider calls to tell us about something: an incoming text, a delivery result, an email bounce. |
| Messaging service | A Twilio object that groups a dealer's texting numbers and holds the webhook addresses for incoming texts and delivery results. |
| Texting registration | The brand and campaign a dealer registers with US carriers (10DLC) before they may send business texts. Not the same as a marketing campaign. |
| Marketing campaign | A message the dealer sends to many customers at once from the CRM. |
| Follow-up sequence | The automatic texts and emails of a sales process, sent to a lead one step at a time (called an enrollment in the system). |
| Reason code | A short code, such as `tenant-inactive`, that the system shows when it refuses or holds something. The table at the end explains each one. |
| Live | A channel (texting or email) is live at a store when its onboarding is finished and the store may send on it. |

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
status. HELP gets its usual reply. Opt-outs, delivery reports and bounces from Twilio and SendGrid are recorded in every status.

**Marketing campaigns pause** for as long as the suspension lasts, however long that is. No recipient is skipped because of the
suspension. When you reactivate the dealer, each paused campaign carries on where it stopped, within about 15 minutes, and sends its
original content, however old that content now is. If a campaign should not go out after a long suspension, cancel it before you
reactivate.

**Follow-up sequences keep running** (a decision the product owner made). Each automatic step that falls due during the suspension is
marked not sent (`tenant-inactive`) and the sequence moves on to its next step. So a lead who was partway through a sequence may have used
up its remaining steps by the time the dealer is reactivated. Those steps are not sent later.

**Appointment reminders** that fall due during the suspension are not sent, and they are not sent later either.

**New leads are kept, not processed.** Lead providers get their usual answer, so they do not retry or complain. The leads are stored in a
held state. They do not trigger the "lead not processed" alarm. When you reactivate the dealer, a background job releases them in the
order they arrived, in batches, and each becomes a normal lead (routed, assigned and alerted as usual).

**Customer replies are kept quietly:**

- A reply from a known customer goes into that customer's conversation. Nobody at the dealer is notified; they see it when they come back.
  The reply is still checked for opt-out wording: if it looks like an opt-out, it is flagged for review and, if nobody decides, becomes an
  opt-out on the usual schedule (two business days). The reply also stops that customer's follow-up sequence, as any reply does. If the
  wording is unclear rather than an opt-out phrase (for example "wrong number"), managers are alerted when the review is due, even if the
  dealer is still suspended.
- A text or email from someone the dealer does not know is held. On reactivation it becomes a lead, with the message in the new lead's
  conversation, and staff at the dealer are notified then.

**Staff** can still open the dealer in the staff console and view or change ordinary settings as the dealer (section 3).

### What happens when a dealer is Closed

- The dealer's users are locked out, and nothing is sent except STOP and HELP answers.
- New leads are refused. Lead providers get the same answer as for an address that does not exist. Nothing is stored.
- Ordinary customer replies are dropped. A STOP is always recorded and confirmed, and an email opt-out is recorded.
- Marketing campaigns that were still sending end at once: every remaining recipient is recorded as skipped with `tenant-inactive`.
- Leads that were held while the dealer was Suspended are never processed.
- The dealer is hidden from the staff dealer list unless you ask for closed dealers. You can still open it in the staff console, but you
  cannot start a view-as-dealer session for it, so you cannot open its dealer administration area or change anything as the dealer.
  Without a session you can still look at its ordinary data read-only (section 3).
- **Closing cannot be undone.** A Closed dealer can never be given another status.

---

## 2. Changing a dealer's status

You can move a dealer between Trial, Active and Suspended in any direction, and close a dealer from any status.

- **A reason is required** for every change (up to 500 characters). It is recorded with your name in the dealer's history. The dealer's
  own history shows the change as made by "DealerDynamo staff".
- **Trial** can take an end date, which must be in the future. The date is shown in the dealer list. Nothing happens when it passes: the
  dealer stays on Trial until you change the status. Setting Trial again without a date removes the date. A date can only be given with
  Trial; any other status removes it.
- **Suspend** when a dealer must be switched off for now (for example unpaid invoices). Everything in section 1 applies at once.
- **Reactivate** by setting the status to Active (or Trial). The held leads are released by a background job, paused campaigns resume,
  and the dealer's users can sign in again.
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
expired or ended it cannot be renewed (`impersonation-expired`): start a new one, with a reason.

**Ending.** Any staff member can end any session, at any time. Ending only takes access away.

**What you can change in a session:** only the dealer's ordinary settings, the ones the dealer could change themselves, such as quiet
hours, the postal address, appointment reminder timing and template, the lead response target, the email sender name, the texting sender
name, the campaign sending rate, and whether texting and email are switched on.

**What you cannot do in a session:**

- change contract limits or staff-only settings (do those in the staff console, as yourself);
- enter, replace or read provider keys (the dealer enters them, or staff enter them in the staff console, never while viewing as the dealer);
- manage users, roles or sign-in methods;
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
connections, and a history of changes.

In bring-your-own mode, this is where the dealer's administrator enters or replaces their provider keys. The keys are never shown back:
only the last few characters, when they were set and by whom.

**Who can open it.** Only a user who is an administrator (the Group Admin role) at **every** store of the dealer. A General Manager
cannot open it, and neither can an administrator of only some of the stores.

> When a store is added to a dealer, the dealer's administrators must be given the administrator role at the new store too. Until they
> are, none of them can open the dealer administration area.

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

---

## 6. Managed and bring-your-own accounts

For each dealer, texting and email are each set up in one of two ways:

- **Managed** (the default). DealerDynamo creates and runs a Twilio subaccount and a SendGrid subuser for the dealer, registers the
  dealer's texting brand and campaign, buys numbers and sets up email on a DealerDynamo subdomain. The steps are in the
  [CRM operations guide](crm-intake.md), section 3A.
- **Bring-your-own.** The dealer already has their own Twilio or SendGrid account and wants to use it. The platform connects to it with the
  dealer's keys and creates as little as possible in it. The dealer's provider bills the dealer.

The mode is a contract limit per channel, set by staff for the whole dealer: `sms.dealerOwnedAccount` for texting and
`email.dealerOwnedAccount` for email (true means bring-your-own). It cannot be set for one store only. Staff then create the dealer's
connection to their account as a bring-your-own connection; a connection whose kind does not match the contract limit is refused
(`account-mode-mismatch`).

**Switching a live channel between managed and bring-your-own is not supported in this release.**

**Usage and allowances.** Usage is still counted for a bring-your-own channel, and the 80% and 100% warnings still fire if a monthly
allowance is set. But sending is never blocked at the allowance, because the dealer pays the provider directly.

### 6.1 Keys for a bring-your-own account

The dealer's administrator enters the keys in the dealer administration area, or staff enter them in the staff console. Either way:

- **The keys are checked with the provider before they are stored.** If the provider rejects them, nothing is stored, the previous keys
  (if any) stay in force, and the reason code says why.
- **Keys for a different account are refused.** Once keys for one account have been accepted, keys for another account are refused
  (`account-changed`).
- **After the first keys are accepted**, staff switch the connection on (to Active). It is not used until then.

**Twilio keys:**

- The **Account SID** and **Auth Token** are always required. Twilio signs the messages it sends us with the Auth Token, so the platform
  needs it even when an API key is given.
- An **API key pair** (key SID and secret) is optional. If given, the platform uses it for everything it does in the dealer's account.
  Use a Standard API key, or leave the key pair out and give only the Auth Token. A Restricted key is checked only for permission to read
  phone numbers when it is entered. The platform also uses the key to read and change messaging services and to send texts, so a
  Restricted key without those permissions is accepted at first and then fails later as `twilio-auth-failed`, which stops texting for that
  dealer. The same happens if the dealer narrows a key's permissions later. A Restricted key that cannot read phone numbers is refused at
  once, also as `twilio-auth-failed`, because Twilio answers it exactly as it answers a wrong key.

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
   switched on (it usually does), set the "provider handles STOP replies" setting (`providerHandlesStopReply`) on this connection now:
   see "Duplicate STOP confirmations" below.
3. The dealer (or staff) enters the keys. Once they are accepted, switch the connection on.
4. Look at the list of the dealer's messaging services. For each one it shows the campaign and whether it is approved, its numbers, and
   where its webhook addresses currently point (the host name only).
5. Connect the chosen messaging service. The platform checks it, then changes **only the two webhook addresses** on that service: the one
   for incoming texts and the one for delivery results. Nothing else in the dealer's account is changed. The texting registration steps are
   then marked done.
6. Assign the dealer's numbers to stores, one at a time. Each number must be in the connected messaging service, and a store may have only
   as many numbers as its contract allows.
7. Mark the STOP handling step done (see below), send the test text for each store, and mark each store live, as for a managed dealer.

**The webhook-replacement warning.** If the messaging service's webhook addresses currently point somewhere else (for example to another
system the dealer uses), connecting it would replace them. The platform refuses (`webhooks-would-be-replaced`) and names the other host.
Tell the dealer that the other system will stop receiving those texts and delivery results. Only once the dealer agrees, connect again and
confirm the replacement.

**What the platform refuses:**

- a service whose campaign is not approved (`campaign-not-approved`), or that has no numbers (`no-numbers`);
- a service set to use each number's own incoming-text webhook instead of the service's (`inbound-webhook-on-number`): the dealer must
  switch that off in Twilio;
- a service that delivers incoming texts by a method other than POST (`inbound-method-not-post`): the dealer must change it to POST in Twilio;
- a different messaging service once one is connected (`service-already-adopted`). Connecting the same service again is safe.

**If the dealer later changes things in Twilio.** The platform checks the connected service every 15 minutes. If the dealer changes its
webhook addresses, turns on per-number webhooks or deletes the service, texting at that dealer is taken out of live (`webhooks-changed` or
`adopted-service-missing`). To repair it, connect the same messaging service again (confirming the replacement if the addresses now point
elsewhere). If the change was per-number webhooks being switched on, connecting again is refused (`inbound-webhook-on-number`) until the
dealer switches that off in Twilio. If the dealer's keys stop working, texting stops (`twilio-auth-failed`) until the dealer enters
working keys. If the campaign loses its approval, the platform shows `campaign-not-approved` on the campaign step but does not take texting
out of live; it clears by itself when the campaign is approved again.

**Duplicate STOP confirmations.** A dealer's own Twilio account usually has Twilio's built-in STOP replies switched on. Twilio then answers
a customer's STOP itself, and the platform would send its own confirmation too, so the customer gets two. To prevent this, set the
"provider handles STOP replies" setting on the dealer's texting connection. The platform still records every opt-out; it just does not
send its own confirmation. There is not yet a way to change this setting after the connection has been created, so set it when you create
the connection. Check it before you mark the STOP handling step done.

### 6.3 Bring-your-own SendGrid

**The steps:**

1. Set the contract limit `email.dealerOwnedAccount` to true, along with email itself and the allowances.
2. Create the dealer's bring-your-own email connection.
3. The dealer (or staff) enters the API key. Once it is accepted, switch the connection on.
4. Connect the account. The platform adds its own **signed event webhook** (the address SendGrid uses to tell us about deliveries,
   bounces, unsubscribes and spam reports). The dealer's other webhooks are not touched.
   - If the dealer's SendGrid plan allows only one event webhook and it is already used by another system, the platform refuses
     (`webhooks-would-be-replaced`) and names the other host. Tell the dealer that the other system will stop receiving those events.
     Only once the dealer agrees, connect again and confirm the replacement.
   - If the plan allows several webhooks and all are in use, the platform refuses (`webhook-limit-reached`). It never chooses which of the
     dealer's webhooks to remove: the dealer must remove one, then you connect again.
5. Set up the dealer's own sending domain, for the whole group or for a store. The platform gives you the DNS records the dealer must
   publish for that domain. Verify it once the dealer has published them and a DMARC record (a DNS record that tells mail servers how to
   treat mail that fails authentication), as in the managed own-domain steps.
6. Send the test email, then sign off email for the group.

**Email is sent only from the dealer's own domain.** There is no DealerDynamo subdomain in bring-your-own mode.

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
| `tenant-closed` | The dealer is Closed. Its status cannot be changed and no session can be started or renewed for it. | None: closing is final. |
| `impersonation-expired` | The session cannot be renewed: it has ended, it has expired, or it has reached 8 hours. | Start a new session, with a reason. |
| `account-mode-dealer-owned` | A managed step (creating a subaccount or subuser, registering a brand or campaign, creating a messaging service, buying a number, setting up the DealerDynamo email subdomain) was run for a channel in bring-your-own mode. | Use the bring-your-own steps (section 6). |
| `account-mode-mismatch` | The connection's kind (managed or bring-your-own) does not match the dealer's contract limit for that channel, or a connection of the other kind is still in use. | Check the contract limit. Switching a live channel between modes is not supported in this release. |
| `account-changed` | The keys belong to a different provider account than the one already connected. Nothing was stored. | Ask the dealer for keys to the connected account. Moving a dealer to another account is not supported in this release. |
| `dealer-owned-needs-verification` | Keys for a bring-your-own account were sent through the route for managed accounts, which does not check them with the provider. | Enter the keys through the bring-your-own route. If you see this in normal use, report it to engineering. |
| `not-dealer-owned` | A bring-your-own action was tried on a channel or connection that is managed. | Check the contract limit and the connection. |
| `dealer-connection-missing` | The dealer has no bring-your-own connection for this channel yet. | Create it (section 6.2 or 6.3, step 2). |
| `dealer-keys-not-verified` | The dealer's keys have not been entered and accepted yet. | Have the dealer enter the keys. |
| `twilio-auth-failed` | Twilio did not accept the keys: a wrong Account SID or Auth Token, a key pair of another account, or a Restricted API key without permission to read phone numbers. Seen during an onboarding step, it means the stored keys stopped working and texting at that dealer stops. | Ask the dealer for the current Auth Token, or a Standard API key. |
| `twilio-account-not-active` | The dealer's Twilio account is suspended or closed at Twilio. | The dealer must reactivate it with Twilio, then enter the keys again. |
| `twilio-account-mismatch` | Twilio answered for a different account than the Account SID on the connection. | Check the Account SID the dealer gave. |
| `twilio-key-scope-missing` | Twilio refused the API key permission to read the account's phone numbers. | Ask for a Standard API key. |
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
| `webhooks-would-be-replaced` | Connecting would replace webhook addresses that point to another system (Twilio messaging service, or a SendGrid plan with room for only one webhook). Nothing was changed. | Tell the dealer what will stop working. Once they agree, connect again and confirm the replacement. |
| `webhooks-changed` | Someone changed or removed our webhook in the dealer's account. That channel is no longer live at the dealer. | Connect the same messaging service (Twilio) or the account (SendGrid) again. |
| `webhook-limit-reached` | The dealer's SendGrid plan has no free event webhook slot. Nothing was changed. | The dealer removes one of their webhooks, then you connect again. |
| `adopted-service-missing` | The connected messaging service no longer exists in the dealer's Twilio account. Texting is no longer live. | Find out what happened with the dealer. The service cannot be swapped for another in this release. |
| `service-already-adopted` | A different messaging service is already connected for this dealer. | Not supported in this release. Connecting the same service again is fine. |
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
live, check these with real provider accounts (the last item needs only a test dealer):

- [ ] **Key checks.** How Twilio and SendGrid really answer the key checks: a good key, a wrong key, a key of another account, a Twilio
      Restricted key without phone-number access, and a SendGrid key missing a permission.
- [ ] **Twilio messaging services.** That the way the platform lists a dealer's messaging services, campaigns and numbers, and the way it
      changes the two webhook addresses on a service, match Twilio's real responses.
- [ ] **SendGrid event webhooks.** That SendGrid's accounts with several event webhooks work as expected: listing them, adding one,
      signing it, and telling a one-webhook plan from a several-webhook plan.
- [ ] **SendGrid webhook permission.** Which key permission, if any, SendGrid requires to add an event webhook.
- [ ] **SendGrid global unsubscribes.** Whether an API key can remove a customer from SendGrid's global unsubscribe list at all.
- [ ] **Twilio Restricted keys.** Which permissions a Restricted API key needs for everything the platform does (reading phone numbers,
      reading and changing messaging services, sending texts), so the guide can name them.
- [ ] **EU SendGrid keys.** How an EU-region SendGrid key is answered by the key check (most likely as `sendgrid-auth-failed`).
- [ ] **Suspension and follow-ups.** Follow-up sequence steps and appointment reminders during a suspension were described from the code
      and have no automated test yet. Suspend a test dealer with a running sequence and a due reminder, and confirm both behave as
      section 1 says.
