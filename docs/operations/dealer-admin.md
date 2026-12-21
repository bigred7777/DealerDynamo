# Your dealership's administration area: a guide for administrators

This guide is for the administrators of a dealership that uses DealerDynamo. It explains how to sign in, what each page of your
administration area shows, what you can change there, how to add the people of your dealership and decide what each can do, how to
enter your Twilio or SendGrid keys if you use your own account, how to chat with DealerDynamo and your colleagues, and what to do when
something is not yours to change.

Your administration area is where you see your own account: its status, how far your texting and email setup has got, what your
contract includes, how much you have used this month, the people of your dealership, the settings you can change yourself, your
messaging providers and a history of changes.

---

## Signing in

**Your invitation.** When DealerDynamo sets up your dealership, the first administrator gets an invitation email. Everyone else gets
one when an administrator invites them on the People page. Open the link in it and choose a password: at least 12 characters, with
upper and lower case letters, a digit and a symbol. The link works once and for 7 days. If it has expired or does not work, ask the
administrator who invited you to send it again (if you are the first administrator, contact DealerDynamo); only the newest link
works. If the
page says "You already have an account", your address already belongs to an account, possibly at another dealership: one address can
belong to one dealership only, so ask to be invited with another address.

**Signing in.** Sign in with the email address the invitation was sent to and your password.

**Two-factor sign-in.** Every account uses an authenticator app (for example Microsoft Authenticator or Google Authenticator) as a
second step. The first time you sign in:

1. Scan the QR code with the app, or type the key shown under it.
2. Enter the 6-digit code the app shows, and choose "Check code".
3. You are shown recovery codes once. Keep them somewhere safe (a password manager, or printed and locked away). Each one can be used
   once instead of a code from the app, for example if you lose your phone. Tick "I have saved these" to carry on.

After that, each sign-in asks for the current code from the app. A code can be used only once, so if a code was just used, wait for the
next one.

**If you forget your password**, choose "Forgot your password?" on the sign-in page. **If you lose your authenticator app and your
recovery codes**, ask another administrator of your dealership to reset your two-factor (see "Reset two-factor" under People). If no
other administrator can, contact DealerDynamo: they can reset it for you. There is no way to do it yourself. After a reset you sign in
with your usual password and set up your authenticator app again, as on your first sign-in, with new recovery codes.

Once you are signed in you land on your administration area. The menu on the left shows your dealership's name, the eight pages,
"CRM" and "Chat" (see "Chat" below). "Sign out" is at the bottom of the menu.

Only an administrator of every one of your stores can open the area. Other users of your dealership land elsewhere: people who work
leads (for example general managers, sales managers and salespeople) on "My day" in the CRM, and everyone else on Chat. If DealerDynamo adds a store, you need the administrator role at the new store too before the
area opens for you again; ask DealerDynamo. If you lose the administrator role while you are using the area, you are taken to Chat,
which says once that your administrator rights were changed; after that you land where your other roles take you when you sign in:
My day if you work leads, otherwise Chat.

How your people work leads and customers in the CRM, and what each role can do there, is in
[Your CRM: a guide for salespeople and managers](crm-daily-work.md).

---

## The eight pages

### Overview

Your account's status (Trial or Active) and, during a trial, when it ends. If your dealership is suspended or closed, the area does not
open at all: you are told that your account cannot use DealerDynamo right now. For texting and for email: whether DealerDynamo runs the
account for you or you use your own, and whether it is live at each of your stores. A list of your stores.

### People

Everyone at your dealership who has an account or has been invited, in three groups: **Active** (they can sign in), **Invited** (they
have not set their password yet; the line says when their link stops working, or that it has) and **Deactivated** (they can no longer
sign in, or their invitation was withdrawn). Each group shows how many people are in it, sorted by name; a group with nobody in it is
not shown. "You" marks you and "Administrator" marks each administrator. If a person's name shows as "Name unavailable", DealerDynamo
could not read it: contact DealerDynamo. Type in "Find a person" to show only the people whose name or
email address contains what you typed. Choose a name to open that person's page.

**Inviting someone.** Choose "Invite a person" and give:

- their **name**, as your colleagues will see it (up to 100 characters);
- their **email address**, the one they will sign in with. It cannot be changed later, and nobody else at your dealership can have it
  (letter case and spaces around it do not make a different address). If someone already has it, the page says so and links to that
  person;
- **Administrator**, if they should be able to do everything at every store and manage your dealership here, including its people;
- otherwise, at least one **role** (with one store, a single list; with several, a list for each store). Each role says in one line
  what it can do, and a person can have more than one. You choose from DealerDynamo's ready-made roles: you cannot create roles or change
  what a role can do.

"Send invitation" emails them a link to join, which works for 7 days. If the email could not be sent, they are still on your list as
Invited and the page says so, with "Send again". If "the email could not be sent" keeps happening, contact DealerDynamo: the problem is
with the sending, not with what you typed. Your dealership can send up to 20 invitation emails an hour (new invitations,
"Send again" and "Invite again" together); the page says when you can try again.

**A person's page.** Their email address, status, whether they are an administrator, and their roles at each store. What you can do
depends on their status:

- **Invited:** "Send again" emails a new link (the earlier link stops working); "Withdraw invitation" stops the link working and moves
  them to Deactivated as "Invitation withdrawn"; "Edit".
- **Active:** "Edit", "Reset two-factor" and "Deactivate" (on your own page, only "Edit").
- **Deactivated, after they had joined:** "Reactivate" makes them Active again with the same roles as before; "Edit".
- **Invitation withdrawn:** "Invite again" emails them a new link and makes them Invited again; "Edit".

**Edit** changes their name, Administrator and roles; never the email address. Changes to what someone can do reach them within a
minute, even if they are signed in. Someone you make an administrator while they are signed in must reload the page or sign in again
before "Administration" appears in their menu. Someone who is no longer an administrator finds out at their next action in the
administration area. If the page sees that someone else changed the same person while you are editing, it says so and
asks you to reload before you can save. It may not always notice: if two administrators save changes to the same person at about the
same time, the last save wins.

**Deactivate** asks you to confirm. A deactivated person cannot sign in. If they are signed in, everything they try is refused: at once
in practice, within a minute at most. On a chat page, "You cannot use this page" replaces the page by itself within about a minute while
that tab is open in front of them; if it is in the background, they see it when they come back to it. On an administration page, they
see it at their next action or when they come back to the tab. Their roles and history are kept. In chat, colleagues
can still read their conversations with them but cannot send new messages.

**Reset two-factor** is for an Active colleague who lost their phone or their authenticator app and their recovery codes. It asks you to
confirm: "Their authenticator app and recovery codes stop working, and they are signed out everywhere within a minute. Their password
does not change. The next time they sign in, they set up their authenticator app again and save new recovery codes. We email them to
tell them. Do this only when you are sure it is really them asking." Anyone who knows their password can then set up an authenticator in
their place, so check that the request really comes from them.

- "{Name}'s two-factor is reset. They will be signed out within a minute.": done, and we emailed them.
- "{Name}'s two-factor is reset, but the email to tell them could not be sent.": the reset stands; let them know yourself.
- "Your dealership can reset two-factor up to 10 times an hour. Try again in about ...": the limit counts resets by your administrators
  and by DealerDynamo together. Nothing was changed.
- "This was not done." with "{Name}'s two-factor could not be reset. Contact DealerDynamo support.": nothing was changed; DealerDynamo
  needs to look at their account.

You cannot reset your own two-factor: another administrator, or DealerDynamo, does it. History shows "{your name} reset {name}'s
two-factor."

**What your colleague experiences.** They get an email, "Your DealerDynamo two-factor sign-in was reset", saying that their authenticator
app and recovery codes no longer work and that they are being signed out everywhere; that their password has not changed; and to contact
your administrator or DealerDynamo straight away if they did not expect it. The email names nobody. Within a minute their session stops
working: their next action takes them to the sign-in page (a chat page open in front of them goes there by itself shortly after), which
says "Your session has ended. Sign in again to carry on where you were." They sign in with their usual password and are taken straight
to "Set up your authenticator app": there is no code step, and a code from their old authenticator does not work. They scan the new QR
code (or type the key), enter the code, and are shown ten new recovery codes to save. Their roles, conversations and history are
unchanged.

**Two rules keep your dealership safe.** You cannot deactivate yourself or switch off your own Administrator: another administrator must
do it. And your dealership always keeps at least one active administrator: if someone is your only active administrator, their
Administrator stays on (the page says why) until you make someone else an administrator. An invited administrator does not count until
they have joined.

**Keep at least two administrators.** If your only administrator leaves, or loses their phone and recovery codes, nobody at your
dealership can open People to make someone else an administrator or reset their two-factor. A second administrator can always step in.
If none can, contact DealerDynamo: they can make someone already active at your dealership an administrator, invite a new
administrator, send an administrator's invitation again, or reset an administrator's two-factor. Each shows in your History as done by
"DealerDynamo staff", and the person concerned is emailed; your other administrators are not. If nobody at your dealership can sign in,
DealerDynamo support chat is out of reach too: email support@dealerdynamo.com. DealerDynamo does not deactivate
anyone: once you have an administrator again, they deactivate anyone who has left.

### Onboarding progress

Every step of setting up texting and email, for your dealership and for each store, with its state in words: Not started, In
progress, Waiting, Needs attention, Failed or Done. When a step has a problem, it says what is wrong in plain words and, where there is
something for you to do, what. You cannot run the steps from here: DealerDynamo does, and the page shows where things stand.

### Messaging providers

Your texting and email accounts. If DealerDynamo runs an account for you, there are no keys to enter. If you use your own Twilio or
SendGrid account, this is where you enter and replace its keys. See "Entering and replacing your keys" below.

### Messaging settings

The settings you can change yourself, such as sending hours (when texts may go out), your postal address, appointment reminder timing, the lead
response target, the email sender name, the texting sender name and the campaign sending rate. Choose "Whole group" or a store at the
top. A store's own value replaces your group's value at that store; you can clear a store's own value so it follows the group again.

Each change shows exactly what will change before you save it. Settings that DealerDynamo sets, and texting or email switches your
contract does not include, are shown with a note instead of a "Change" button.

### Contract and limits

What your contract includes (texting, email, monthly allowances and similar), for the whole group and each store, with any change that
is already scheduled, and the lead sources DealerDynamo has approved for you, with the day each was approved. Read only: to change your
contract or your lead sources, contact DealerDynamo.

### Usage

This month's texts and emails, for the group and each store, against your allowance where you have one. A warning shows at 80% and
again at 100% of an allowance, with what happens at the limit. If you use your own provider account, sending is never stopped at the
allowance, because you pay the provider yourself.

### History

Every change to your account, newest first: settings, contract limits, provider connections and keys, your account status, staff
viewing your area, and your people (who invited whom and as what, invitations sent again or withdrawn, names, roles and Administrator
changed, people deactivated and reactivated, two-factor reset). Each entry says what changed, where, when and who. The page shows the latest 50 entries; "Show more" shows up to 200.
It never shows a setting's value or a key, and it names
people by their name, never by email address.

**"DealerDynamo staff" in History.** DealerDynamo staff can open your administration area as you, for example to walk you through your
settings or to change one for you. Every time they do, History shows when the visit started and, if they ended it, when it ended. Any
change they make shows "DealerDynamo staff" as who made it. It does not show the staff member's name; if you want to know more about a
change, contact DealerDynamo. "DealerDynamo" on its own (without "staff") means a change the platform made by itself.

When you ask DealerDynamo for help with your people (above, "Keep at least two administrators"), staff act from their own console, not
from your area. History then shows, for example, "DealerDynamo staff invited {name} as an administrator.", "DealerDynamo staff made
{name} an administrator.", "DealerDynamo staff reset {name}'s two-factor." or "DealerDynamo staff sent {name}'s invitation again". To
invite an administrator, make someone an administrator or reset two-factor, staff must give a reason, which DealerDynamo keeps in its own
records with the staff account that acted; sending an invitation again asks for no reason. History never shows a reason or which staff
member acted.

While viewing as you, staff can change your messaging settings and nothing else. They cannot see, enter or replace your keys, and
they cannot clear a store's own value from your area. They can see your People page and each person's page, but cannot invite,
change, deactivate or reactivate anyone, reset anyone's two-factor, or send an invitation, from your area.

---

## Chat

"Chat" in your menu opens your dealership's chat. Beside it, a number shows how many messages you have not read yet. In chat, the menu
has **Colleagues**, **DealerDynamo support**, **CRM** and **Administration**, which takes you back to your administration area.

**Colleagues.** Everyone else at your dealership, with whether they are Online, Away or Offline, and a count of messages from them you
have not read. Choose a person to chat with them, one to one; only the two of you see that conversation in DealerDynamo. Conversations between
colleagues are not shown in DealerDynamo's staff tools: DealerDynamo staff see only the support conversation.
Nobody sets a status: it is Online while someone is using DealerDynamo, Away when they have stepped away (no use for 5 minutes, or the
DealerDynamo tab is in the background), and Offline as soon as they sign out, or a few minutes after they close DealerDynamo without
signing out. A person you invite appears here, with their status, once they have
accepted their invitation; until anyone has, the page says "Nobody else at your dealership can chat yet". A colleague who has been
deactivated stays in the list as "No longer active" if you have a conversation with them: you can read it but not send new messages.

**DealerDynamo support.** One conversation between your whole dealership and DealerDynamo. Everyone at your dealership who may use
support sees all of it, and each of your colleagues' messages shows their name. DealerDynamo's messages are always signed
"DealerDynamo support", whoever wrote them. Who may use it: administrators and general managers. There is no set
reply time. An answer appears by itself.

**Writing.** Type in the "Message" box. Enter sends; Shift+Enter starts a new line. A message can be up to 4,000 characters, and you can
send up to 30 a minute. A message cannot be changed or removed once it is sent. Older messages load with "Show earlier messages" at the
top of a conversation.

**New messages** appear by themselves and raise the counts in the menu. If the connection is lost, a line at the top says
"Reconnecting. New messages may be delayed."; chat keeps working and catches up when the connection is back.

**While DealerDynamo staff view your area as you,** that view has no chat. Staff write to you only in DealerDynamo support, where
their messages always show as "DealerDynamo support".

---

## Entering and replacing your keys

This applies only if you use your own Twilio or SendGrid account.

**DealerDynamo sets up the connection first.** For Twilio, DealerDynamo records which Twilio account is yours, so you do not enter
your Account SID here. The page says "DealerDynamo set up this connection". Until then it says DealerDynamo is setting it up.

**Twilio.** Choose "Enter keys" and give:

- the **Auth Token** of your Twilio account, always: Twilio signs the messages it sends us with it;
- optionally a **Standard API key** and its secret. If you give one, DealerDynamo uses it for everything it does in your Twilio account.
  Otherwise leave both API key fields empty.

**SendGrid.** Give an API key with the eight permissions listed on the page.

**What happens when you save.** Your keys are checked with the provider before anything is stored. If the provider refuses them, nothing
is stored, the keys you had before stay in use, and the page says why in plain words, with a short code you can quote to DealerDynamo.
Keys for a different Twilio or SendGrid account than the one DealerDynamo connected are refused; to change accounts, contact
DealerDynamo.

**What is stored and what is never shown.** The keys are encrypted when they are saved and are never shown again, to you or to
DealerDynamo staff. The page shows only the last few characters ("Key ending 91c7"), when the keys were last changed and by whom. The
secret fields (the Auth Token, the API key secret, the SendGrid key) are emptied after every attempt.

**The first keys do not switch the connection on.** DealerDynamo switches a new connection on once your keys are accepted; the page says
so. After that, replacing the keys takes effect straight away: messages are sent with the new keys at once.

**Replacing a Twilio Auth Token.** For 24 hours after you replace it, DealerDynamo still accepts incoming texts and delivery reports that
Twilio signed with the previous Auth Token, so nothing in flight is lost. That is the only use of the previous token: whether it still
works at Twilio is up to Twilio and you. This does not apply to SendGrid keys.

---

## What you cannot change here, and whom to ask

Contact DealerDynamo to:

- change your contract, an allowance, or whether you use your own Twilio or SendGrid account;
- change which Twilio or SendGrid account is connected, or switch a connection on or off;
- run or repeat an onboarding step, or take a store or a channel out of live;
- give your administrators access to a new store (when DealerDynamo adds one), or create a role or change what a role can do;
- reactivate a suspended account;
- a new invitation link for an administrator who has not joined yet, for example if your first administrator's link expired before
  anyone else at your dealership became an administrator (DealerDynamo can send it again);
- reset your two-factor if you have lost your authenticator app and your recovery codes and no other administrator of your dealership
  can do it (there is no way to do this yourself);
- make someone an administrator, or invite a new one, if none of your administrators can sign in any more (see "Keep at least two
  administrators" under People);
- look into it if "the email could not be sent" keeps appearing when you invite people.

Settings that show "DealerDynamo sets this." are not yours to change; ask DealerDynamo if one needs a different value.
