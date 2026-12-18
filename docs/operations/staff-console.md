# The staff console: staff guide

This guide is for DealerDynamo staff who use the staff console to set up and look after dealers. It says what each screen does and what
happens when you use it. The rules behind the screens (what each account status means, what bring-your-own accounts allow, every code
you may see) are in the [staff guide to dealer accounts](admin-console.md). The technical setup is in the
[CRM operations guide](crm-intake.md). Answering dealers in "Dealer chat" is in the [dealer chat guide](chat.md).

> The repository is public. Never paste a dealer's keys, tokens, phone numbers, real domains or account ids into a ticket, a chat or this
> guide. The examples use placeholders such as `dealer.example.com`.

---

## Signing in

Staff sign in with their email address and password, then a code from an authenticator app on their phone. Two-factor sign-in is
always required for staff.

**The first time.** After your password, the console asks you to set up an authenticator app (for example Microsoft Authenticator or
Google Authenticator). Scan the QR code, or type the key shown under it, then enter the 6-digit code the app shows. The console then
shows your recovery codes **once**. Each one lets you sign in once without your phone. Copy them somewhere safe, such as a password
manager, tick "I have saved these" and continue. If you leave or reload that page first, the codes are lost.

**Every time after that.** Enter your email address and password, then the code from the app. A code works only once: if it is
refused, wait for the next one. Without your phone, choose "Use a recovery code instead".

**Forgotten password.** "Forgot your password?" on the sign-in page sends a reset link by email. There is no tool to reset a staff member's
two-factor: if you lose your phone and your recovery codes, ask whoever manages staff accounts.

**Signing out.** "Sign out" is at the bottom of the menu on the left. The console also signs you out when your session ends, and asks
you to sign in again.

---

## The dealer list

"Dealers" in the menu opens the list of every dealer, 50 to a page, with:

- the dealer's name (open it to see the dealer's page);
- its account status: Active, Trial (with the trial end date, for example "Trial until 31 Dec 2026", or "Trial ended" once that day has
  passed), Suspended or Closed;
- how many stores it has;
- for texting and for email, how many stores are live out of the total ("2 of 3 live", "Not started" when none is, "No stores"), and
  "Own account" when the dealer uses its own Twilio or SendGrid account;
- the date it was created;
- "View as dealer admin" (not for a closed dealer): see [Viewing as a dealer](#viewing-as-a-dealer).

Search by any part of the name, filter by account status, and tick "Show closed" to see closed dealers, which are hidden otherwise.
If one dealer's figures cannot be read, its row says "Figures unavailable" and the rest of the list is unaffected. The search and the
filters are part of the page's address, so you can send someone a link to the same view.

---

## Creating a dealer

"New dealer" on the dealer list opens the form. Every field is required:

- **Dealer group name**, **First store name** and **Dealer code**.
- **Time zone** of the first store.
- **Plan**: CRM; CRM and websites; or full DMS (CRM, websites and dealer management). It decides which parts of the platform the dealer
  can use.
- **Administrator's name** and **email address**: the dealer's first administrator, who gets an invitation email to set a password.

"Create dealer" creates the dealer on Trial, with no trial end date, and opens its page. If the dealer was created but the invitation
email could not be sent, the dealer's page says so and offers to send it again. Later, until the administrator joins, the dealer's page
lists them under "Administrators waiting to join" in "People and access" (see "People and access" below).

If the console gets no answer while saving, it says that nothing was confirmed and links to the dealer list searched for the name (in a
new tab), so you can check whether the dealer exists before you try again. The form keeps what you typed. Pressing "Create dealer" again
first looks for a dealer with that name: if one exists (or the list cannot be read), nothing is sent. Once a dealer with the name was
found, tick "Create another dealer with this name" only if you really need a second one.

---

## A dealer's page

The dealer's page shows its name, its account status, how many stores it has, **"Open chat"** (the dealer's support conversation, see
the [dealer chat guide](chat.md); offered for every status), "View as dealer admin" and "Change status". Below are four tabs:
**Texting**, **Email**, **Contract limits** and **Settings**. A closed dealer's page says "This dealer is closed", and nothing on it can
be changed; "Open chat" stays, to read the conversation. Above the tabs, "People and access" lists the dealer's people and holds the
tools for a dealer that cannot help itself (next section; not for a Closed dealer).

### People and access

Staff do not manage a dealer's people: the dealer's administrators do that on their own People page (see the
[dealer administration guide](dealer-admin.md)). "People and access" is for when the dealer cannot help itself: nobody there can sign
in as an administrator, an administrator's invitation never arrived, or someone lost their phone and their recovery codes and has no
other administrator to reset their two-factor. It is shown for every dealer that is not Closed, whether or not it has an administrator
who can sign in: the reason you give and the dealer's History are the control. It has:

- **"Invite an administrator"**, a button at the top.
- **"Administrators waiting to join"**: anyone invited as an administrator who has not accepted yet, each with "Send invitation
  again". Not there when nobody is waiting.
- **"Everyone at this dealer"**: a table of the dealer's people by name, with their status ("Active", "Invited, not joined yet",
  "Deactivated", or "Invitation withdrawn" for someone whose invitation was withdrawn before they joined), whether they are an
  administrator, and the actions that apply: **"Make administrator"** for an Active person who is not an administrator, and **"Reset
  two-factor"** for anyone who has joined (Active or Deactivated).

You see names only: never an email address or a person's roles. Names are stored encrypted under the dealer's own key: a name that
cannot be decrypted shows as "Name unavailable", and while the key-encryption key cannot be reached the people table may answer "The
service is temporarily unavailable." (try again in a moment); the dealer's page itself still opens, with "Name unavailable" for the
administrators waiting to join. The table is in the application's name order, so names with a hyphen or an
apostrophe can sit differently from a dictionary's ([people-data-encryption.md](people-data-encryption.md)).

**Before you act.** Checking who is asking is up to you and happens outside the console: the console cannot tell you who is asking.
Confirm the request through a contact already on record for the dealer, never through details given in the request itself. A message
from the dealership in its support chat is not proof enough for inviting an administrator or making someone one. Write in the reason how
you checked. The dealer's existing administrators are not emailed when you invite an administrator or make someone one: the dealer's
History is their only sign of it.

**Reasons.** "Invite an administrator", "Make administrator" and "Reset two-factor" each open a window that asks for a **reason** (1 to
500 characters). The reason is kept in DealerDynamo's own audit record with your staff account; no console screen shows it. The dealer
never sees the reason or which staff member acted: their History shows the change as made by "DealerDynamo staff". The people concerned
are emailed (below); the emails name no staff member. "Send invitation again" asks for no reason.

What "Invite an administrator", "Make administrator" and "Reset two-factor" say when done is shown at the top of the section, and the
table is read again ("Send invitation again" mostly answers on its own line, below). If you left the page before the answer came, it
is shown as a short pop-up message instead, wherever you are in the console. If the table was out of date (for example the person was
deactivated by the dealer a moment ago), the window closes, the section says what happened and the table is read again. Other refusals
stay in the window with what you typed.

#### Invite an administrator

Give the person's **name** (how the dealer's people will see them, up to 100 characters), their **email address** (the one they will
sign in with; it cannot be changed later) and a reason. The same rules apply as when the dealer invites someone. "Send invitation" adds
them as Invited, with the Administrator role at every store, and emails them a link to join that works for 7 days. They then show under
"Administrators waiting to join" until they accept.

- "{Name} is invited as an administrator. We emailed them a link to join, which works for 7 days.": done.
- "{Name} is invited as an administrator, but the email could not be sent.": the invitation exists; use "Send invitation again".
- "The invitation was not sent." with "Someone at this dealer already has this address." under the address. The console does not say
  who has it. The window adds: "If they are Active in the list, use Make administrator. If they are waiting to join as an administrator,
  send their invitation again. Otherwise staff cannot change them: invite the administrator at another address, or make another Active
  person an administrator, who can then reactivate them or invite them again."

These invitations do not count toward the dealer's limit of 20 invitation emails an hour, and staff invitations have no hourly limit of
their own. The dealer's History shows "DealerDynamo staff invited {name} as an administrator."

#### Make administrator

For an Active person who is not an administrator. It gives them the Administrator role at every store, exactly as the dealer's own
Administrator checkbox does; their other roles stay. The person is emailed that they are now an administrator. What it says:

- "{Name} is now an administrator at every store. We emailed them to say so. Changes to what they can do apply within a minute.": done.
  If they are signed in, they reload the page (or sign in again) to see "Administration" in their menu.
- "{Name} is now an administrator at every store, but the email to tell them could not be sent.": the change stands; let them know
  another way.
- "{Name} is already an administrator. Nothing was changed.": someone made them one meanwhile; nothing is recorded and no email is
  sent.
- "{Name} is not active, so they cannot be made an administrator. Nothing was changed.": they were deactivated meanwhile. To add an
  administrator, use "Invite an administrator".

The dealer's History shows "DealerDynamo staff made {name} an administrator."

#### Reset two-factor

For anyone who has joined. Their authenticator app and every recovery code stop working, two-factor is switched off on their account and
they are signed out everywhere within a minute. Their password does not change. The next time they sign in, they enter their password and
are taken through setting up an authenticator app and saving new recovery codes, as a new person is. They are emailed that their
two-factor was reset. Do this only when you are sure the request really comes from them or from their dealer (see "Before you act"):
anyone who knows their password can then set up an authenticator in their place. A reset does not clear a sign-in lockout: someone
locked out after too many wrong passwords or codes signs in again once the 15-minute lockout ends.

- "{Name}'s two-factor is reset. They will be signed out within a minute." ("{Name}'s two-factor is reset." for a Deactivated person):
  done, and they were emailed.
- "{Name}'s two-factor is reset, but the email to tell them could not be sent.": the reset stands; let them know another way.
- "{Name}'s two-factor could not be reset. Their account needs an engineer to look at it." with "Nothing was changed.": their sign-in
  account could not be matched to them. The window closes and the table is read again. Tell engineering.
- "Two-factor can be reset up to 10 times an hour for each dealer, counting resets by the dealer's own administrators. Try again in
  about {time}.": the dealer's resets this hour, staff's and the dealer's together, reached 10. Nothing was changed.

The dealer's History shows "DealerDynamo staff reset {name}'s two-factor."

Use it for a dealer's administrator who has no colleague administrator to do it (an administrator cannot reset their own two-factor).
When the dealer has another administrator who can sign in, that administrator can reset a colleague's two-factor from the colleague's
page in their own area, without calling DealerDynamo.

#### Send invitation again

When someone was invited as an administrator (the first administrator you named when creating the dealer, one the dealer invited as an
administrator, or one you invited) and has not accepted yet, they are listed under "Administrators waiting to join": "{Name} has not
accepted the invitation yet." with a button **"Send invitation again"**. Use it when the administrator says the email never came, or
when their 7-day link has expired.

"Send invitation again" makes a new link, which works for 7 days, and emails it; the earlier link stops working. What the line then says:

- "The invitation was sent to {Name} again. The earlier link no longer works.": done.
- "A new invitation was made, but the email could not be sent. Try again later.": the new link exists but its email did not go out
  (the email service failed); press the button again later. If it keeps happening, tell engineering (section 8 of the
  [staff guide to dealer accounts](admin-console.md), "Account emails").
- "{Name} is no longer waiting for an invitation." with "The list has been read again.", at the top of the section: they joined or the
  invitation was withdrawn meanwhile; there is nothing to send, and they leave the list.
- "{Name} is no longer listed at this dealer. Nothing was changed." with "The list has been read again.", at the top of the section.
- "The dealer's people are being changed right now. Try again in a moment.": one of the dealer's administrators is changing their
  people at this very moment; try again.
- Anything else: "The invitation was not sent again." with the reason.

The dealer's History shows each send as "DealerDynamo staff sent {name}'s invitation again", never your name. These sends do not count
toward the dealer's limit of 20 invitation emails an hour.

#### When the dealer's only administrator is gone

If the dealer's only administrator has left, or cannot sign in and the dealer has nobody else who can open People:

- If someone else at the dealer is Active and should be the administrator, use "Make administrator" on them.
- Otherwise use "Invite an administrator" for the person the dealer names.
- If the administrator is still there but lost their phone and recovery codes, use "Reset two-factor" on them.
- If the administrator never accepted their invitation, use "Send invitation again".

An administrator who has left keeps their Active administrator account: staff cannot deactivate anyone. Tell the new administrator to
deactivate them on People.

Once the dealer has an administrator again, they manage their own people. The dealer guide tells dealers to keep at least two
administrators.

#### Other answers

- "The dealer's people are being changed right now. Nothing was changed. Try again in a moment." (for "Send invitation again": "The
  dealer's people are being changed right now. Try again in a moment."): the dealer's administrators, or another staff member, are
  changing the dealer's people at that moment.
- A Closed dealer: nothing about its people can be changed. The section is not shown on a Closed dealer's page; if the dealer was closed
  while the page was open, the change is refused, "{Dealer} is closed, so nothing about its people can be changed. Nothing was changed."
  shows, and the page turns read only.
- "We could not confirm whether ...": the console got no answer, or a server error, so the change may or may not have been made. What
  you typed is still there; check the table before you try again.

### Changing status

"Change status" opens a short menu with the changes that make sense from the current status:

| Now | You can choose |
|---|---|
| Trial | Make Active, Change trial end date, Suspend, Close |
| Active | Suspend, Set to Trial, Set to Active again, Close |
| Suspended | Reactivate, Set to Trial, Close |
| Closed | Nothing: closing is final |

Each choice opens a window that lists, in plain words, what will happen, and asks for a **reason** (up to 500 characters). The reason is
kept in DealerDynamo's own records with your staff account. The dealer's History shows the change as made by "DealerDynamo staff" and
never the reason.

- **Trial** can take an end date, a day after today. Leave it empty for no end date. Nothing happens when the date passes: the dealer
  stays on Trial until you change it.
- **Set to Active again** is for an Active dealer whose held leads did not appear after a suspension: it starts releasing them again.
- **Close** also asks you to type the dealer's name exactly. Closing cannot be undone.

If someone else changed the dealer's status while the window was open, the window says so and asks you to tick "I have checked that this
change is still right" before you go on. What each status does is in section 1 of the [staff guide to dealer accounts](admin-console.md).

---

## Contract limits

The Contract limits tab lists what the dealer's contract allows, in three tables: **Texting**, **Email** and **At the allowance**. Each row
shows the limit, its value, whether it applies to the whole group or one store, and since when (or "Default" when nothing was set). The
dealer's administrators will see the same list, read-only, once the dealer administration area is built. Under each monthly allowance, a bar per store shows this month's use; at 80% and
at 100% of an allowance a warning appears at the top of the tab with a button to raise it.

**Changing a limit.** "Change" on a row opens a form under its table:

- **New value**.
- **Applies to**: the whole group, or one store (a store's own value replaces the group's at that store).
- **Starts**: today, or on a later date.
- **Contract reference**: the contract or order form the change comes from.
- **Reason**: why you are making the change. It is recorded with your name.

Before you save, the form says in one sentence exactly what will be saved. If the limits changed in the meantime (someone else saved a
change, or a scheduled change started), nothing is saved and the form shows the new sentence instead, so you can check it and save again.

**Scheduled changes** are listed under the tables. "Cancel" on one asks for a reason and says what the limit will be afterwards before
you confirm. A change that has already started cannot be cancelled: change the limit instead.

**The two "Account" rows** (managed or the dealer's own account, for texting and for email) can be changed only while that channel has no
connection yet. Once onboarding has started they say "Set during onboarding. Changing it needs engineering."

The rules (one change replaces the old value in one step, what a cancelled change puts back) are in section 5 of the
[staff guide to dealer accounts](admin-console.md).

---

## Settings and approved lead sources

The Settings tab shows the dealer's settings grouped by subject: sending hours, texting, email, campaigns, leads and appointments,
business details. Choose **Whole group** or a store under "Show settings for". Each row says its value, where the value comes from (the
store's own value, the group's, or the default) and who can change it.

- **Change** opens a form with the new value and a **reason**. You change settings as yourself, never as the dealer, and every change
  needs a reason.
- **Clear back to the group value** (**Clear back to the default** for a store-only setting; a store's own value only) removes it,
  with a reason, so the store follows the group value again, or the default when the group has none. The panel says what the value will be before you confirm. Texting and email on or off have no
  group value: clearing a store's "off" goes back to On.
- If someone else changed the same setting while your form was open, nothing is saved: the form says so and offers "Reload".

**Approved lead sources** (lead sources whose consent the dealer may rely on for texting, see the
[CRM operations guide](crm-intake.md#third-party-lead-consent-override)) are listed at the bottom of the tab. "Add a lead source" lets you
pick one of the dealer's own lead sources, with a reason (give the contract reference and the dealer's indemnity acknowledgement). A
new dealer has none to pick until its first lead arrives from a source. Removing a source needs a reason too. The list only has an effect
while the contract limit "Third-party lead consent" is allowed; after a change, update the campaign text at Twilio to match, as the tab
reminds you.

A closed dealer's settings and lead sources can be looked at but not changed.

---

## The texting and email wizards

The Texting and Email tabs set up each channel step by step. Both work the same way:

- On the left, the list of steps, each with its status in words: **Not started**, **In progress**, **Waiting** (on Twilio or SendGrid),
  **Needs attention**, **Failed** or **Done**. Choose a step to open it on the right.
- Each step says what it does and who or what completes it. Its button runs it. Anything that costs money, sends a real message or
  changes the dealer's own account asks you to confirm first, and says what will happen.
- A step that waits on the provider shows when it last changed and "Refresh now". The page also refreshes by itself.
- A step that needs attention says why, what to do, and a **code for support** to give engineering.
- Steps done by hand (such as Carrier opt-out and Go live) have **Mark as done**, with a reason.
- **Next** opens the following step once the current one is done.
- A step that runs for a while keeps running if you move to another step or tab; its result is shown when you come back.

Which steps you see depends on whether the dealer uses a **managed** account (DealerDynamo runs it, the default) or its **own** account.
That is set by the "Account" contract limit before onboarding starts (see Contract limits). If texting or email is not in the dealer's
contract, the tab says so and links to Contract limits.

### Texting, managed account

1. **Business details**: the legal name, tax ID (EIN), address and contact Twilio needs.
2. **Twilio account**: creates the dealer's Twilio account under DealerDynamo's.
3. **Register business**: sends the business details to Twilio for review. They cannot be replaced here while Twilio reviews them or
   after it approves them.
4. **Register brand**: registers the brand with the carriers. Twilio charges for it.
5. **Campaign**: the use case and two to five sample messages, sent to the carriers for review, which can take several days. Twilio
   charges for it.
6. **Messaging service**: points the dealer's Twilio messaging service at DealerDynamo, so replies, delivery reports and opt-outs arrive.
7. **Carrier opt-out**: mark it done once the store will not answer STOP twice (see "STOP replies" below).
8. **Phone number** (per store): buys a local number, in an area code if you give one. Twilio charges for it every month.
9. **Test text** (per store): sends a real text to a phone you type, which must belong to a customer of the dealer who agreed to texts
   (for example a staff member added as a customer). It is not sent during the store's quiet hours. The step is done when the text is
   reported delivered.
10. **Go live** (per store): puts the store live for texting, with a reason.

Choose the store at the top for the per-store steps. **Register a store under its own tax ID** gives a store its own business details,
brand, campaign and later its own phone number; until its own Twilio account exists it keeps texting through the group, and it can be
undone until something is created at Twilio for it.

**Buying a store's own number.** Once a store on its own registration has its own messaging service, the Phone number step offers "Buy
this store's own number". Do it **once**. The console cannot tell afterwards whether that number was already bought, so it asks you to
confirm that it buys an additional number, and the success message ends "Do not buy it again." A repeat is guarded only by: one purchase
at a time for the dealer, and the store's limit "Phone numbers per store". If the limit is reached, the purchase is refused and the step
links to Contract limits. Raise the limit first only if the contract really allows another number.

### Texting, the dealer's own Twilio account

The dealer must already have, in Twilio, a registered brand, an **approved** campaign, a messaging service linked to it and their numbers
in that service. Nothing is registered or bought in the dealer's account.

1. **Twilio account**: enter the dealer's Account SID and say whether Twilio already sends STOP replies for this account (see below).
   Nothing is created in the dealer's account. "Use a different Account SID" is offered only until keys are stored.
2. **Keys**: enter the Auth Token (and, optionally, an API key pair). Twilio checks them before they are stored; they are never shown
   back. Once accepted, **switch the connection on**, with a reason. The step is done only then.
3. **Choose messaging service**: "Load the dealer's messaging services" lists each service with its campaign status, its numbers and
   where its webhooks pointed when the list was read. Connecting changes only the service's two webhook addresses (incoming texts and
   delivery results), and the first confirmation never replaces anything. If DealerDynamo finds an address pointing elsewhere, nothing
   is changed: the console reads the list again and names every address that would be replaced, then asks you to confirm, which you
   should do only once the dealer has agreed. While the list cannot be read, Connect is not offered. The registration steps are then done.
4. **Carrier opt-out**: mark it done once the store will not answer STOP twice.
5. **Choose number** (per store): pick one of the service's numbers. A number another store uses cannot be picked. Nothing is bought.
6. **Test text** and **Go live**, as for a managed account. The test text is not offered while the dealer's connection is not switched on,
   or while Twilio refuses its keys: the step says why.

**STOP replies.** A dealer's own Twilio account usually answers STOP itself. Tick "Twilio already sends STOP replies for this account"
only if it does: DealerDynamo then sends no confirmation of its own, but still records every opt-out. If you tick it while Twilio's own
replies are off, the customer gets no confirmation at all. If you leave it unticked while Twilio's own replies are on, DealerDynamo still
sends its own confirmation: the customer may get two confirmations, or Twilio may block ours (it is then recorded as not sent). Which of
the two Twilio does has not been checked yet. "Change the STOP setting" on the Twilio account step changes it later, with a reason. For a
managed account the setting is shown but not changed here: ask engineering.

### Email, managed account

1. **SendGrid account**: creates the dealer's SendGrid account under DealerDynamo's, with a key that can only send email.
2. **Sending domain**: sets up the dealer's sending address on DealerDynamo's domain. It may wait while the DNS records spread.
   "Run again" sets it up again (needed for a store added later).
3. **Test email**: choose the store and type a real customer's address. Sent again with "Send another test email".
4. **Go live**: puts every store of the dealer live for email, with a reason.

**The dealer's own domain (optional).** The dealer can send from its own domain instead, for the whole group or for one store (choose it
at the top):

1. **Request the domain**: type the domain. The step shows the DNS records the dealer must publish, each with whether SendGrid has found
   it. "Show the records again" reads them again. "Use a different domain" replaces it, until it is verified.
2. **Verify the domain**: SendGrid checks the records, then DealerDynamo checks the DMARC record (below). The first check is confirmed;
   after that "Check now" checks again. Nothing checks by itself. Every check first reads the setup again: if the domain was changed or
   requested again meanwhile (by someone else, or in another tab), nothing is checked, and the step shows the domain requested now,
   whose first check is confirmed.
3. **Domain in use**: done by itself once the domain is verified.

**In managed mode a verified domain starts sending at once.** As soon as the check succeeds, the store (or every store of the dealer
without a domain of its own) sends its email from that domain, even if Test email and Go live are not done yet. The confirmation says so.
Verify only when the dealer is ready for those stores to send email.

### Email, the dealer's own SendGrid account

1. **SendGrid account**: first the console asks whether the dealer's SendGrid account is in the **EU region**. EU-region accounts are not
   supported in this release: if the answer is yes, nothing is saved; tell the dealer and stop. If you do not know yet, find out first.
   Then save the dealer's own SendGrid account. Nothing is created in it.
2. **Keys**: enter an API key with the eight permissions the step lists (at least those, and preferably only those). SendGrid checks it
   before it is stored. Then switch the connection on, with a reason.
3. **Connect account**: adds DealerDynamo's signed event webhook. The dealer's other webhooks are not touched. If the dealer's plan has
   no free webhook, nothing is changed: the console names what is in the way and asks before anything is replaced.
4. **The dealer's own domain**, as above, for the group or a store. Email is sent only from the dealer's own domains in this mode.
5. **Test email**, for a store with a verified domain. Not offered while the connection is switched off or SendGrid refuses its key.
6. **Go live**, with a checklist: the account is connected, a verified domain, the test email delivered, staff sign-off. Stores without a
   domain of their own or the dealer's are listed as not live.

### The DMARC record

Before a domain can be verified, the dealer must publish one DMARC record for it. It is a TXT record named `_dmarc.` followed by the
domain, for example `_dmarc.dealer.example.com`. The minimum DealerDynamo accepts is:

```
v=DMARC1; p=none
```

- There must be **exactly one** DMARC record at that name. Two or more count as none.
- It must be on **that exact domain**. A record on a parent domain does not count for a sending domain below it.
- A stricter existing policy (`p=quarantine` or `p=reject`) is fine: the dealer does not need to change it.

If the record is missing, the verify step says so; if the lookup could not be made, it says to check again later.

### Taking a store or a dealer out of live

**Texting:** "Take this store out of live" on the store's Go live step, with a reason. **Email:** "Take email out of live" on Go live,
with a reason. Marking the step as done again puts it live again; accounts, numbers, domains and test results stay.

While a store is out of live for a channel:

- **Single messages** (replies, follow-up steps, appointment reminders) that it would send on that channel are marked not sent, and are
  not sent later.
- **Campaigns** sending from that store on that channel pause. They are checked again every 15 minutes and carry on if the store is put
  live again within 24 hours. If the pause lasts 24 hours without a break, every remaining recipient is skipped and the campaign ends.

This is the same for texts and for email. For a managed email account, "Take email out of live" stops only stores that send from
DealerDynamo's domain: stores sending from a verified domain of their own or the dealer's keep sending. For the dealer's own SendGrid
account it stops every store.

### What the warning banners mean

For a dealer with its own account, the platform checks the dealer's Twilio or SendGrid account every 15 minutes. When something changed
there, a banner appears at the top of the wizard, above every step. It starts with the name of the step concerned, then says what
happened; most have a button that opens the step to repair:

| Banner (in short) | What it means | What to do |
|---|---|---|
| Webhooks changed (texting) | Someone changed or removed DealerDynamo's webhook addresses on the connected messaging service. Texting is no longer live. | "Go to Choose messaging service" and connect the same service again. If its addresses now point elsewhere, confirm the replacement. |
| Messaging service missing (texting) | The connected messaging service no longer exists in the dealer's Twilio account. Texting is no longer live. | Find out what happened with the dealer. It cannot be swapped for another service here: ask engineering. |
| Twilio no longer accepts the keys | The stored keys stopped working. Texting at that dealer stops. | "Go to Keys" and enter working keys. Texting resumes once they are accepted; the banner clears at the next check. |
| Twilio refused permission to read the service | The key lost permission to read the connected service. Texting stays live. | Ask the dealer to check the key's permissions, or "Go to Keys" and enter working keys. It clears by itself on the next good check. |
| Campaign not approved | The dealer's campaign lost its approval in Twilio. For information: texting stays live for now. | The dealer gets the campaign approved in Twilio. It clears by itself. |
| Webhook changed (email) | Someone changed or removed DealerDynamo's event webhook, or turned its signing off. Email is no longer live. | "Go to Connect account" and connect the account again. |
| SendGrid no longer accepts the key | The stored API key stopped working. Email at that dealer stops. | "Go to Keys" and enter a working key. |
| SendGrid refused permission to read the webhook | The key lost permission to read the webhook. Email stays live. | Ask the dealer to restore the key's permissions, or enter a working key. |

The codes behind each banner are in section 7 of the [staff guide to dealer accounts](admin-console.md).

---

## Viewing as a dealer

You can open a dealer's own administration area as the dealer's administrator sees it, for example to walk the dealer through their
settings or to change a setting for them. The rules behind it are in section 3 of the
[staff guide to dealer accounts](admin-console.md); what the dealer sees is in the [dealer administration guide](dealer-admin.md).

**Starting.** Choose "View as dealer admin" on the dealer's row in the dealer list or on the dealer's page. A window explains that you
will see exactly what the dealer's administrator sees and that your changes are recorded as staff acting for the dealer. Give a
**reason** (required, up to 500 characters), for example "The dealer asked for help with quiet hours", and choose "Start viewing". The
reason is recorded with the view. If you already have an open view of this dealer, the window offers "Carry on viewing" or "End it"
instead. If another member of staff is also viewing as this dealer, the window says so, without saying who. "View as dealer admin" is
not offered for a closed dealer.

**The banner.** While you view as the dealer, a banner stays at the top of every page: "You are viewing as {dealer}'s administrator.
Changes are recorded as staff acting for the dealer.", the time left and when the view ends, and "Stop and return to staff console".
For a suspended dealer it adds that settings can still be changed. The time shown is worked out from the server's clock, so it stays
right even when your computer's clock is wrong: if the server still counts the view as open, the view carries on, whatever your
computer's clock says.

**Time.** A view lasts 30 minutes. With 5 minutes left the banner says so and offers "Stay 30 more minutes", which extends the view
from that moment. A view can last at most 8 hours from its start; near that point the banner says when it must end. A view that has
already run out cannot be extended: start a new one, with a reason.

**What you can do.** Look at every page of the dealer's area, People included (who has an account or an invitation, and each person's
roles), and change the dealer's messaging settings (the ones the dealer could change themselves).

**What you cannot do.** The pages hide what you cannot do, and the server refuses it anyway:

- chat: the dealer's area has no Chat entry while you view it, and the staff menu's "Dealer chat" is hidden on the view's pages (open
  Dealer chat as yourself);

- see, enter or replace the dealer's provider keys (the Messaging providers page shows a note instead; enter keys in the Keys step of
  the texting or email wizard, as yourself);
- clear a store's own value (do that on the dealer's Settings tab, with a reason);
- invite, change, deactivate or reactivate any of the dealer's people, reset their two-factor, or send them an invitation (the dealer's
  administrators do that on their People page). Staff's own tools for a dealer that cannot help itself are in "People and access" on
  the dealer's page, used as yourself (see [People and access](#people-and-access));
- change contract limits, the account status or anything else outside the dealer's settings (use the staff console, as yourself).

**How it ends.**

- "Stop and return to staff console" ends the view and takes you back to the dealer's page, with "You stopped viewing as {dealer}." If
  ending it could not be confirmed, you are still taken back, and the message says when the view ends by itself; you can also end it
  from "View as dealer admin" on the dealer's page.
- When the time runs out, the tab stops the view by itself: it waits for a change you already sent, checks once with the server (a
  view you renewed in another tab carries on), then takes you back to the dealer's page with a notice that says why. When another member
  of staff ends it (or you end it in another tab), or the dealer is closed, the next page you open or the next change you save is
  refused, and you are taken back the same way. Anything you had not saved has not been saved. You are never signed out for this.
- If you simply go elsewhere in the console, the view stays open until its time runs out, and a message says how long; "View as dealer
  admin" on the dealer's page offers to carry on with it. Reloading the page carries on with the same view.

**Everything is recorded.** Every request made while viewing (every page you open) is recorded against you; the reason is recorded when
the view starts, and each change you save carries it too. So open only the pages you need. The dealer's own History shows "DealerDynamo staff" for your changes and for each
view's start and end, never your name.

---

## Dealer chat

"Dealer chat" in the menu, below "Dealers", opens the inbox of dealers' support conversations; beside it, the number of dealerships
waiting for an answer. Open a conversation from the inbox, or with "Open chat" on a dealer's page. How the inbox is ordered, what
"Waiting" means, what dealers see of you and what you cannot see are in the [dealer chat guide](chat.md).

---

## A closed dealer, a suspended dealer

- **Closed:** every tab can be looked at, nothing can be changed, and "Change status" and "People and access" are not offered. Its
  support conversation can be read ("Open chat") but not answered.
- **Suspended:** everything can still be changed, but nothing is sent: the test text and test email are not offered, and the steps say
  why. Finish onboarding tests before you suspend a dealer, or after you reactivate it. You can still write in its support
  conversation; its users read it once the dealer is reactivated.
