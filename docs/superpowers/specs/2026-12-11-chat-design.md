# Chat: design

Where section 11 disagrees with an earlier section, section 11 is what was built.

Date: 11 Dec 2026. Follows `2026-12-08-admin-console-design.md` section 11. The owner asked for the calls to be made on his behalf; each one is marked **Call** with its reason so it can be overruled.

## 1. Intent

Chat is required for the first public release. Two things are wanted:

1. A dealership can talk to DealerDynamo, and DealerDynamo staff can talk to each dealership.
2. The users of one dealership can see each other, with a status, and talk to each other.

One rule sits above both: a dealership never sees or reaches another dealership's users or messages.

## 2. Goals, non-goals, anti-goals

**Goals**

- A support conversation between each dealership and DealerDynamo, live in both directions.
- One-to-one conversations between users of the same dealership, with a colleague list showing Online, Away or Offline.
- Unread counts where people will see them (menus, lists).
- A home for chat for dealership users who are not administrators, who today have only a placeholder page.
- The first realtime client in the web app, built so later features (live usage alerts, CRM notifications) reuse it.

**Non-goals (this release)**

- Group rooms inside a dealership.
- Attachments, images, links previews, formatting. Messages are plain text.
- Editing or deleting a sent message.
- Typing indicators and per-message read receipts.
- Email, text or push alerts for a missed chat.
- Search.
- Inviting or managing dealership users. No such screens or endpoints exist today (see 9.1).
- Retention or purge. Nothing in the platform purges data today; chat follows that until a platform-wide rule exists.

**Anti-goals**

- A staff member's identity shown to a dealership.
- Message text or names carried in a broadcast to people who may not read them.
- Chat reachable while staff "view as dealer".
- Staff tools that read a dealership's internal conversations.

## 3. Calls

| # | Call | Why |
|---|---|---|
| C1 | **One support conversation per dealership**, shared by all staff. No private staff threads. | Nothing depends on one staff member being in; the whole history is in one place. |
| C2 | On the dealer side the support conversation is open to users holding a new permission, **`chat.support`**, granted by default to the Group Admin and General Manager role templates and backfilled into existing dealers' roles from those templates. | Support talk includes contract and billing matters; a dealership should choose who takes part. |
| C3 | Dealers see staff as **"DealerDynamo support"**, never a name or address. Staff see which staff member wrote each message (their sign-in address). | Matches the existing rule that History shows "DealerDynamo staff". Staff need to know who answered. |
| C4 | Inside a dealership: **one-to-one conversations only**, between any two Active users of the same dealership, whatever their stores or roles. No permission is needed. | The requirement is "see the other users in their own dealership and chat with them". Stores are a data boundary for customer records, not for colleagues. |
| C5 | **Status is Online, Away or Offline.** Online: the app is open and used in the last 5 minutes. Away: open but idle for 5 minutes, or the tab hidden. Offline: no sign of the app for 150 seconds. Nobody sets a status by hand. (see 11) | Honest, automatic, and cheap. A manual status is a later addition. |
| C6 | Staff show **no status** to dealers, and the support conversation promises no response time. | A status for a shared team is misleading; wording about hours is a business decision not yet made. |
| C7 | **Staff cannot open a dealership's internal conversations.** No staff endpoint returns them, and chat does not exist under "view as dealer". | Anti-goal. Stated limit: this is enforced by the application, not the database; the database boundary is the dealership (9.4). |
| C8 | **Dealership users get their own Chat area at `/chat`** with its own small shell. Non-administrators land there after sign-in in place of the placeholder page. Administrators reach it from a "Chat" entry in the administration menu and can go back. | The administration area is deliberately closed to other features; a separate area avoids weakening that. It also gives non-administrators a home until the CRM screens exist. |
| C9 | Staff get **"Dealer chat" at `/chats`**: an inbox of dealerships ordered by waiting-longest first, and one page per dealership's conversation. A dealer's page in the staff console links to it. | Staff work across dealers; the inbox is where waiting dealers are noticed. |
| C10 | **Messages are sent with ordinary requests and delivered live as a nudge**: the server pushes only identifiers ("conversation X has message 41"), and the client then reads the message through the permission-checked API. | Keeps the existing rule that broadcasts carry identifiers only. A dropped push costs a delay, never a lost message. |
| C11 | Messages are **kept and never edited or deleted** by anyone. The application's database role may read and insert messages, not update or delete them. | A support record that can be altered is not a record. |
| C12 | A message is plain text, **1 to 4,000 characters** after trimming. A user may send **30 messages a minute**; more are refused with the standard rate-limit answer. | Bounds storage and abuse. This is the first rate limit on a signed-in endpoint. |
| C13 | Each send carries a **client-generated id**; sending the same id again returns the stored message instead of a duplicate. | The web client retries a write once on a stale antiforgery token, and people double-press. |
| C14 | **Suspended dealer:** its users cannot sign in, so they cannot chat; staff can still read the support conversation and write to it (seen on reactivation). **Closed dealer:** staff read only. | Follows the existing meaning of the two statuses. |
| C15 | A **disabled user** disappears from the colleague list. Conversations with them stay readable; sending to them is refused. (see 11) | History is kept; nobody talks into a void. |
| C16 | Message text is **not written to the audit log or to application logs**. A staff message writes an audit entry of who and when, without the text. | Same treatment as customer messages. |
| C17 | New realtime channel for staff: a **separate staff connection** that only staff may open. The dealership connection keeps refusing staff. | The two audiences never share a channel; the existing refusal and its tests stay true. |

## 4. Approaches considered

**A. Requests to send, identifier-only pushes to deliver (chosen).** Everything a person reads comes through a permission-checked request. Pushes are best effort; clients re-read on reconnect and on focus. Fits the existing hub ("clients call nothing"), the existing identifier-only rule, and the existing test style. Cost: one extra read per delivered message.

**B. Send and receive over the realtime connection.** Fewer round trips. But it makes the hub a second API surface with its own authorisation, validation, rate limiting and idempotency, none of which exist there today, and it puts message text on a channel whose group membership is checked only at connect.

**C. Polling only, no realtime.** Simplest. Fails the intent: a support chat that updates every 30 seconds is not a chat, and status would be stale.

A is chosen because it reuses what is already proven and keeps one place where access is decided.

## 5. What people see

### 5.1 Dealership users: `/chat`

- A shell with the dealership's name and a menu: **Colleagues**, **DealerDynamo support** (only with `chat.support`), and, for administrators, **Administration** (back to `/admin`). Signed in as, Sign out.
- **Colleagues** lists every other Active user of the dealership: name, status, an unread count, and the time of the last message. People with unread messages first, then Online, Away, Offline, then by name. Choosing a person opens the conversation with them.
- A **conversation** shows messages oldest to newest with the sender's name and time, grouped by day; older messages load on request ("Show earlier messages"). A text box at the bottom; Enter sends, Shift+Enter makes a new line; a character count appears near the limit.
- **DealerDynamo support** is the same conversation view. Staff messages are labelled "DealerDynamo support". A dealership colleague's messages in it are labelled with their name, so administrators see what each other wrote.
- Unread counts show beside both menu entries and, for administrators, beside "Chat" in the administration menu.
- A new message arriving while another page of the area is open is announced politely to screen readers ("New message from {name}") and raises the count. It never moves focus.
- If the live connection is lost the area says so in one line ("Reconnecting. New messages may be delayed.") and keeps working by re-reading.

### 5.2 Staff: `/chats` (see 11)

- **Dealer chat** in the staff menu with a count of dealerships waiting.
- The **inbox** lists dealerships that have a support conversation: dealer name, status pill (as on the dealer list), "Waiting since {time}" when the last message is from the dealership and unanswered, otherwise "Answered", and the time of the last message. Waiting first, longest wait first. Dealerships that never wrote are not listed; a staff member starts a conversation from the dealer's page.
- A **dealership's conversation** at `/chats/{dealer}`: the same conversation view. Each dealership message shows the user's name; each staff message shows the staff member's sign-in address, or "You".
- "Waiting" clears when any staff member replies. Opening the conversation does not clear it (C1: the team owes an answer, not a glance).
- For a Closed dealer the text box is replaced by a line saying the dealer is closed.

### 5.3 What nobody sees

- No chat entry, count or page while staff view as a dealer.
- No way for one dealership's user to name, find or address another dealership's user: every list and every send is resolved inside the signed-in user's dealership.

## 6. Server design

### 6.1 Data

New schema `chat` (added to the schema list in the tenant-policy rebuild procedure). All tables carry the dealership id and fall under row-level security automatically, except the inbox.

- **`chat.Thread`**: kind (`Support` or `Direct`), the direct pair key (the two user ids in order; unique per dealership), last sequence number, last message time, and for support threads the sequence of the last dealership message and of the last staff message. At most one `Support` thread per dealership (unique filtered index). App access: read and write, no delete.
- **`chat.ThreadMember`**: thread, user, last-read sequence. Two rows per direct thread; for the support thread, one row per user who has opened it. App access: read and write, no delete.
- **`chat.Message`**: thread, sequence (unique per thread, gap-free, assigned in the same transaction that advances the thread), sender kind (`User` or `Staff`), sender user id (users), staff subject (staff; never returned to dealers), body, sent time, client message id (unique per thread and sender). App access: read and insert only.
- **`chat.SupportInbox`**: one row per dealership with a support conversation: last message time, waiting-since time (null when answered). No text, no names. This is a cross-dealership table, so it is excluded from row-level security and reachable **only through procedures**: one the application calls after a support message (it accepts only the dealership in the session), one staff call to list it.

EF class names avoid the existing customer-messaging names: `ChatThread`, `ChatThreadMember`, `ChatMessage`.

### 6.2 Permission

`chat.support` appended to the permission list; added to the Group Admin and General Manager templates; a backfill gives it to each existing dealership's roles made from those templates.

### 6.3 Endpoints for dealership users (`/api/chat`, never available under "view as dealer")

| Operation | Purpose |
|---|---|
| `GET /api/chat/summary` | Unread totals for the menu: colleagues, support (when permitted). |
| `GET /api/chat/colleagues` | Other Active users with status, thread id if one exists, unread count, last message time. |
| `PUT /api/chat/direct/{userId}` | Find or create the conversation with a colleague. Refused for oneself, an unknown user, another dealership's user (all answered "not found") or a disabled user. |
| `GET /api/chat/support` | Find or create the dealership's support conversation. Needs `chat.support`. |
| `GET /api/chat/threads/{id}/messages?before=&after=&take=` | A page of messages by sequence, newest page by default; `after` catches up. Only for a member (direct) or a permitted user (support). |
| `POST /api/chat/threads/{id}/messages` | Send: client message id and body. Replay of the same id returns the stored message. |
| `PUT /api/chat/threads/{id}/read` | Mark read up to a sequence. Never moves backwards. |
| `PUT /api/chat/presence` | Heartbeat with state `active` or `away`, every 60 seconds while the app is open. |
| `DELETE /api/chat/presence` | Sent on sign-out. |

A thread id that is not the caller's to read answers "not found", the same as one that does not exist.

### 6.4 Endpoints for staff (`/ops`)

| Operation | Purpose |
|---|---|
| `GET /ops/chat/inbox` | The inbox rows joined with dealer name and status; a count of waiting dealerships. |
| `GET /ops/tenants/{id}/chat/messages?before=&after=&take=` | The support conversation only. Staff messages carry the staff member's address and whether it is the caller. |
| `POST /ops/tenants/{id}/chat/messages` | Reply or start. Creates the support conversation if needed. Refused for a Closed dealer. Writes an audit entry without the text. |

There is no staff endpoint for direct conversations.

### 6.5 Status (presence) (see 11)

Held in Redis only, per dealership and user, with a 150 second life renewed by the heartbeat. Colleague lists read it. When a user's state changes (first heartbeat, active to away, sign-out) the server nudges the dealership's connections with the user id; expiry after a crash is not pushed, so an open colleague list also re-reads every 60 seconds.

### 6.6 Realtime

- **Dealership connection (existing hub).** New nudges, identifiers only: a direct message nudges the two members; a support message nudges a new per-dealership support group that a connection joins at connect when its user holds `chat.support`; a status change nudges the dealership. The API sends these itself through the shared backplane after the message is stored. A failed nudge is logged and dropped.
- **Staff connection (new hub, `/hubs/staff`).** Staff only, full sign-in with two-factor, same origin check, WebSockets only, closed on cookie expiry, re-checked every interval (still a staff account, sign-in not revoked). It refuses the "view as" header. One group for all staff; nudges carry the dealership id.
- The dealership hub keeps refusing staff exactly as today.

### 6.7 Rules that stay true

- No endpoint here is marked writable under "view as dealer"; the list stays exactly one endpoint.
- The web allow-list for the "view as" headers stays at ten operations; none is a chat path.
- `/api/chat` is added to the documented API prefixes so the typed client covers it. The "view as" headers are not documented on it.

## 7. Web design (see 11)

- **Realtime client.** The SignalR client library, used from one sanctioned module beside the API client (the only other place allowed to open a connection). It connects after sign-in, stops on sign-out and when another tab ends the session, reconnects with back-off, and on every reconnect tells chat queries to re-read. Staff and dealership users connect to their own hub.
- **`src/features/chat/`** holds the shared pieces (conversation view, message list, text box, colleague list, status dot, unread count), the dealership area and the staff pages. The real clock is banned there, as in the other new areas.
- **Routing.** `/chat/*` for dealership users (the new landing page for non-administrators; `/welcome` goes away), `/chats` and `/chats/{dealer}` for staff. The disabled "Chat (coming)" entries become real ones; in "view as" mode the administration menu shows no chat entry.
- **Accessibility.** The message list is a log region that announces new messages politely; the text box has a visible label; counts are announced as "3 unread"; everything works by keyboard; axe runs on every state.

## 8. Testing

- Data tests: the new tables are covered by the existing grant and row-level-security suites, plus a list for this plan; the inbox procedures refuse another dealership.
- API tests: two dealerships, two users each. Every endpoint is tried across the boundary (other dealership's thread id, other dealership's user id) and inside it (a third user reading a direct thread; a user without `chat.support` reading support). Idempotent send, rate limit, ordering under concurrent sends, staff rules for Suspended and Closed, impersonation refused on every chat endpoint.
- Hub tests: staff refused on the dealership hub (unchanged), dealership users and "view as" refused on the staff hub, nudges reach exactly the intended connections.
- Web tests: fake chat server and a fake realtime connection; no real waits.
- End to end: staff and a dealership administrator exchange messages live in two browsers. Conversations between colleagues cannot be driven end to end, because there is no way to add a second dealership user (9.1); they are covered by API and web tests.

## 9. Things the owner should know

### 9.1 Colleague chat has nobody to talk to yet

There are no screens and no endpoints for inviting or managing a dealership's users; a dealership has only the first administrator created with it. Colleague chat and status will be built and tested, and will come alive when user management exists. The support conversation works from day one. User management is the natural next project.

### 9.2 Staff see each other's addresses in the support conversation

Staff have no display name today, only a sign-in address. It is shown to staff only.

### 9.3 First rate limit on a signed-in endpoint

The limiter fails open if Redis is down, as it does elsewhere.

### 9.4 Internal conversations are private from staff by application rule

The database isolates dealerships from each other. Inside a dealership, who may read which conversation is decided by the application. Staff tools expose only the support conversation.

### 9.5 Nothing is ever removed

Messages are kept indefinitely, including for Closed dealers, like all other data today.

## 10. Left to the builder

Exact wording of every sentence (in the dealer's voice in `/chat`, the staff's in `/chats`), the layout of the conversation view, index choices, the shape of the fake realtime connection for tests, and how the colleague list is ordered within a status.

## 11. Decisions made during the build (11 to 12 Dec 2026)

The owner approved the plan on 12 Dec 2026 with its nine decisions: one shared support conversation per dealership (C1); `chat.support`
for the dealer side, given to Group Admin and General Manager by default (C2); dealers see "DealerDynamo support", staff see each
other's sign-in address (C3); one-to-one colleague chat with automatic Online, Away and Offline (C4, C5); no staff access to a
dealership's own conversations and no chat while viewing as a dealer (C7); `/chat` for dealership users and "Dealer chat" at `/chats`
for staff (C8, C9); text only, 1 to 4,000 characters, 30 messages a minute, never edited or deleted (C11, C12); no group rooms,
attachments, typing indicators, read receipts, missed-chat alerts or search; colleague chat built but with nobody to talk to until
user management exists, so the end-to-end tests cover the support conversation only.

These rulings changed or added to the design above while it was built. The [dealer chat guide](../../operations/chat.md), "Chat" in
the [dealer administration guide](../../operations/dealer-admin.md) and section 9 of the
[staff guide to dealer accounts](../../operations/admin-console.md) describe the result.

**Where the build departs from the design**

- **Status is decided by heartbeat age, not by "5 minutes idle" on the server (C5).** Several tabs or devices may report at once, so
  the server keeps the last `active` and the last heartbeat of each user: Online while the last `active` one is under 75 seconds old,
  Away while any is under 150 seconds old, otherwise Offline. The app still sends `away` after 5 idle minutes or while hidden, so a
  single idle tab shows Away up to about 75 seconds later than C5 says. The Redis entry lives 10 minutes (collection only), not 150
  seconds (6.5); a heartbeat stamped in the future counts as now.
- **Inactive colleagues stay in the list when a conversation exists (C15).** They are marked no longer active, shown Offline, readable
  and counted as unread, and cannot be written to (409 `chat-user-disabled`, also for opening a new conversation). C15 said they
  disappear; without them a readable conversation could not be reached.
- **`/api/me` gained the dealership's name** (`tenantName`), for the chat area's shell of users who are not administrators.
- **The administration menu's chat entry is a slot** filled by the route table in dealer mode only; the administration area imports
  nothing from chat and makes no chat request.
- **Whether a user may use support is read from `GET /api/chat/summary`** (`supportUnread` is null when not permitted), not from
  `/api/me`, which carries roles, not permissions.
- **Staff connections close after three failed re-checks in a row**, and a staff re-check also requires the account to still exist,
  be staff and have two-factor on (6.6 named only "still staff, not revoked"). Dealership connections keep the existing keep-open rule.
- **The inbox (5.2):** a Closed dealer is listed but never waiting, and its row says "Closed. No reply possible." instead of "Answered";
  the inbox shows "Trial" without its end date (the conversation page shows the full status); dealers that wrote are ordered waiting
  first, longest wait first, then the most recent conversation first. Under `/view-as/...` the staff menu has no "Dealer chat" at all.
- **`/welcome` stays as a redirect** to each person's start page (7 said it goes away). Users who are not administrators land on
  `/chat`; this supersedes the placeholder page of the admin console design's section 12.
- **The viewer's own messages read "You" on both sides**; every other sender is shown exactly as the server sends it.
- **"Open chat" is on a dealer's page for every status, Closed included**, so staff can always read a dealership's history; for a
  Closed dealer it is the only action.
- **After a reply refused with `tenant-closed`, the staff conversation page reads the dealer and the inbox again once**, so the header
  and the menu count say Closed at once; the typed text stays, read only.
- **Enter never sends while an input method is composing** (nor the Enter that ends a composition): text in languages typed through
  an input method is not cut off mid-word.
- **No chat at all while staff view as a dealer, on either side:** the dealer's area has no Chat entry, and under `/view-as/...` the
  staff menu shows no "Dealer chat" entry and reads nothing (not even its count), from the start form and loading pages onwards.
- **Status changes pushed (6.5):** a change is pushed on the first heartbeat, on a return to active and on sign-out. Going Away happens
  by the clock (the last `active` heartbeat growing old) and is not pushed, nor is going Offline by silence; with the colleague list's
  60-second re-read, a colleague sees Away about 15 to 135 seconds after the app turned `away`.
- **The inbox lists every dealership with a support conversation (5.2)**, including one that never wrote but that staff wrote to
  first; it shows as "Answered".
- **Two more announcements (7):** besides "New message from {name}", the chat area says "New message in DealerDynamo support" for a
  support message that arrives while the person is elsewhere in the area, and "{n} new messages" when several arrive in one read. A
  conversation announces only what arrives after its first read since it was opened, so reopening it never repeats what the area
  already said.
- **An administrator who loses the administrator right** during a visit is taken to `/chat`, where a notice says so once ("You no
  longer have access to the administration area").
- **A removed `chat.support` lasts up to 60 seconds** (the permission cache), and the live support nudges until the next connection.
- **Unread counts and the staff inbox are read again every 60 seconds while the page is visible**, besides nudges, focus and
  reconnects, so a lost nudge or a support group not joined costs at most about a minute. Nothing of this runs under "view as".
- **The hubs accept the WebSocket handshake over HTTP/2** (found by the production-build end-to-end test, 12 Dec 2026). Over HTTP/2 a
  browser opens a WebSocket with an extended CONNECT, which the antiforgery check refused. The check now skips exactly a WebSocket
  CONNECT on the connection endpoint of either hub; the hub origin check, which refuses any other origin on every `/hubs` path before
  authentication, is what protects the handshake, as it already did for the HTTP/1.1 upgrade.

**Rulings on the server**

- Data: an own `chat` schema under the tenant policies (the migration re-applies the policy procedure first); the inbox is reachable
  only through two procedures, touched under the conversation's lock in sequence order, so waiting follows message order; a CHECK keeps
  the direct pair key canonical; frozen scripts for the inbox and the permission backfill.
- Sending: the conversation is locked, the time is taken under the lock and never before the previous message's; checks run as access,
  validation, replay, rate limit, re-check under the lock, store; a replay never counts, touches or nudges; a body needs a visible
  character; sending advances the sender's own read marker; marking read with no sequence means the latest.
- A support conversation's id on the shared routes without `chat.support` answers 404; 403 only on `GET /api/chat/support`. A user who
  never opened support sees all of it as unread (shown as 99+ above 99).
- Status: heartbeats limited to 30 a minute; clearing is not limited (one client can cause at most about 60 nudges a minute); sign-out
  also clears status on the server, bounded at 2 seconds.
- Staff: the inbox is read in one batch on the platform connection; staff addresses are resolved in one identity query, a deleted
  account shows "DealerDynamo staff"; the staff rate limit is per staff member across all dealers; each staff message writes an
  `Ops:ChatMessage` audit row (operator, thread, sequence) in the send's transaction.
- Deadlocks: with read-committed snapshot off, a user's send and their own summary or colleague read can deadlock. Chat runs a
  deadlock victim (SQL error 1205) again, at most three times, on the summary, colleague and message reads and on the whole of a send
  (its transaction rolls back whole; the client message id makes a repeat harmless; the nudge and the audit row belong to the attempt
  that commits). Production must run with read-committed snapshot on; the migrator does not change database options.
- Hubs: operators are admitted only on the staff hub's own paths without the view-as header; a dealership connection joins its
  support group only after a permission read that succeeds within 5 seconds; nudges are sent by one singleton, bounded at 1 second,
  never throwing.

**Rulings on the web app**

- One realtime module (`src/api/realtime.ts`) loads the SignalR client lazily (the app's first separate chunk), with logging off and
  its own reconnect loop (0, 2, 5, 10, then every 30 seconds; an attempt gives up after 20 seconds; the back-off resets only after 30
  seconds connected), and asks the API whether the session still exists after a failed attempt. Every chat query is read again on each
  connect.
- A conversation is one query merged by sequence; catch-up reads after the highest message held without a gap; a stored own message
  past a gap triggers a catch-up; the list is a log region with announcements off and a separate polite line ("New message from
  {name}"); a refused send keeps the text read only with a plain line, said once to screen readers, and said again if writing ends a
  second time in the same visit.
- The chat area's shell reads the colleague list every 60 seconds and on each nudge (one read at a time); counts leave out the
  conversation on screen; the Reconnecting line is shown only while reconnecting and said once.
- A session that ends (sign-out, expiry, another tab, or a check that finds the account refused or replaced by another) clears the
  query cache, chat included, so the next account never sees the previous one's conversations or colleagues.
- A send that fails, even after the person has left the conversation, is kept for that conversation in memory (the text and its client
  id, for failures worth sending again): as soon as the text box is empty (on return, or after another message was sent) the text, the
  "not sent" line and "Send again" under the same id are there; text being typed is never replaced. It goes when that message is sent,
  its text changed, it is refused for good, or with the session; another message's success never removes it. One entry is kept per
  conversation, so a second failed send replaces a waiting one; typing the waiting text again by hand sends it under a new id and the
  waiting copy is still offered (known leftovers).
- Found by the end-to-end tests in a real browser (12 Dec 2026): a conversation opened at its oldest loaded message instead of its
  newest; and a read marker answered after the person had left the conversation did not refresh the menu's count. Both fixed, each
  with a unit test. In forced colours the unread count now keeps a border of its own.
