# CRM screens, project 2: the showroom floor

Date: 23 Dec 2026. Status: built; see section 12.

The owner asked to continue with the next CRM project in the agreed order and approved one Showroom page with the up queue beside the
board, manager controls, a "you're up" toast, starting points on the customer and lead pages, and a day picker. Every choice below that the
owner did not state himself is marked "my call".

## 1. Intent

A dealership's showroom has two shared facts that everyone on the floor needs at a glance: whose turn it is to take the next customer who
walks in (the up queue), and who is in the building right now and with whom (the showroom board). The server has kept both since an
earlier plan, with the rules a floor needs: a fair rotation, people who are away are skipped, a salesperson who takes a customer goes to
the bottom, and a visit moves the customer's opportunity forward to Showed. None of it has a screen.

This project gives the greeter, the salespeople and the sales manager one page for the floor, so a walk-in is logged in a few seconds, the
right salesperson is told at once, and nobody is forgotten in the building at closing time. It is the second of four CRM screen projects
(daily work is built; manager set-up and marketing follow).

## 2. Goals, non-goals, anti-goals

### Goals

1. Anyone who works leads at a store can open Showroom and see, live, the up queue in order and the customers in the showroom now.
2. A walk-in is logged from that page in one dialog: an existing customer found by search or a new one with a name and optionally a phone
   or email; fresh, be-back or appointment; the next person up by default, or a named salesperson.
3. The salesperson who gets the customer is told on whatever CRM page they have open ("You're up"), unless they logged it themselves.
4. A visit is ended with an outcome, by the salesperson or anyone who works leads at the store. A visit left open on an earlier day is
   still shown and can still be ended.
5. A salesperson manages their own place: join, leave, away, back. A manager can move people up and down and remove someone.
6. The customer page and the lead page can start a walk-in for that customer.
7. A manager can look at the visits of an earlier day.
8. The screens follow the web app's existing rules without exception (section 8), and every screen and important state has a mockup on
   the design canvas and an entry on the website's Screens pages in a new group "CRM: showroom".

### Non-goals (this project)

- A wall display for a showroom television, and any layout for phones or tablets.
- Showroom figures on the store dashboard (visits, time in store, closing ratio by up type).
- A greeter role. Roles and what they may do belong to project 3; until then logging a walk-in needs `lead.write`.
- Changing a visit after it is logged (another salesperson, another up type, another customer), deleting a visit, or reopening one.
- Changing the rotation rules (who goes to the bottom when, how away works). The server's rules are shown, not changed.
- Putting someone else into the queue, or marking someone else away. A person joins and steps away themselves; a manager can only reorder
  and remove.
- Marking an appointment as showed from the walk-in dialog in the same write (see section 10, call 4).

### Anti-goals (a failure even if it works)

- A walk-in logged twice because the outcome of the first try was unclear and the screen offered a blind retry.
- A customer's name, phone number or email in a URL, a log line, the browser console, an error report, a push message or browser storage.
- A control shown to someone who may not use it, answering 403 when pressed.
- One store's queue or visitors shown under another store after the store is switched.
- A queue order on screen that differs from the server's without saying so (a stale order acted on silently).
- Weakening any existing guarantee: store scoping (a store outside the person's stores is "not found"), the queue's fairness rules, the
  customer-matching rule for new customers.

## 3. Constraints (found in the code, 23 Dec 2026)

1. The showroom operations exist under `/api/showroom` and are tested, but none is in the OpenAPI document, and the web client is typed
   from that document.
2. `GET /api/showroom/{store}/board?date=` lists the visits that **arrived** on one store-local day (default today), newest first. A visit
   that arrived yesterday and was never ended is on no "today" board, so today nobody would see it or end it, and its salesperson would
   stay "with a customer" in the queue.
3. The board needs the store's time zone to know its day. A store with no time zone makes the board fail with a server error, as the
   dashboard API still does (project 1 only stopped the web from calling it). There is no problem type for "no time zone" yet.
4. `crm.showroom.visit_started` carries the visit, the store and the salesperson, but not who logged it. As with lead assignment in
   project 1, the screen cannot tell "someone gave you a customer" from "you logged your own".
5. Showroom and queue events are already delivered to browsers (ids only), to every signed-in user of the dealership, and the web client
   drops them today. There is no personal push for a visit (the personal push of project 1 exists only for lead assignment). (The missing
   per-store group is a known gap from project 1 and is not changed here.)
6. Queue changes answer with the whole queue. Reordering must list exactly the current members; a list whose membership no longer
   matches is refused with 400. But a list with the right members in an **old order** is accepted: a walk-in that sent its taker to the
   bottom a second earlier would be silently undone by a manager's reorder made from the old screen.
7. Logging a walk-in with no salesperson named and nobody available is refused: 409 `no-salesperson-available`. A named salesperson must
   be active and hold `lead.write` at the store, and need not be in the queue; if they are in it, they go to the bottom like anyone else.
   An unnamed walk-in goes to the first member who is Available **and** still active with `lead.write` at the store; members who are not
   are skipped, and the queue answer does not say which members those are.
8. A new customer typed in the dialog is matched first by the existing customer-matching rule: the same email, or the same phone together
   with the same last name, reuses the existing customer; a phone alone never matches; an ambiguous match creates a new customer flagged
   as a possible duplicate. The answer says which customer the visit was logged for, but not whether it was a new or an existing one.
   The server accepts a second open visit for a customer who already has one at the store.
9. Ending a visit takes an outcome of 1 to 200 characters of free text. A visit that has already ended answers 409
   `visit-already-ended`. Visits have no version for optimistic concurrency and no update operation.
10. Board rows carry the customer's and the salesperson's names (read once per board). The queue carries display names. A name that
    cannot be decrypted reads "Name unavailable"; a key outage answers 503.
11. Permissions as seeded: salespeople and BDC agents hold `lead.read` and `lead.write`; managers also hold `lead.assign`.
12. Logging a walk-in has no idempotency key, like the other CRM writes (known gap).

## 4. Approaches considered

**A. One Showroom page: the queue beside the board (chosen by the owner).** Greeter, salespeople and manager look at the same thing.
Logging a walk-in and ending a visit are dialogs on the page.

**B. Two pages, Up queue and Showroom board.** Each is simpler, but the greeter flips between them to see who is next and who is on the
floor. Rejected.

**C. Fold it into My day.** No new menu entry, but My day is personal and the showroom is a shared view of the store. Rejected.

Within A, two further choices (both my call):

- **Open visits come from their own query, not from the day's board.** "In the showroom now" lists every visit at the store that has not
  ended, whatever day it arrived. It needs no time zone, so it works at a store that has none, and it closes the overnight gap in
  constraint 2. The day's board then only supplies the visits that have left. The alternative, widening the board's answer, would change
  an existing contract and still fail without a time zone.
- **Reordering by buttons, not by dragging, through a new "move one person" operation.** Move up and Move down on each row each ask the
  server to move that person past the neighbour the screen showed; when the queue has changed so that they are no longer neighbours
  the server refuses and the screen reloads, so a press made from an out-of-date screen can never undo someone else's change
  (constraint 6). The existing whole-order operation stays as it is and is not used
  by the screens. Dragging needs a second, keyboard-accessible way anyway, and a queue of a dozen people does not need it.

## 5. What gets built

### 5.1 Where it lives

A new entry **Showroom** in the CRM menu, after Appointments, at `/crm/showroom`, shown to people with `lead.read` at the selected store.
It follows the store selector like Leads and the dashboard. The page is guarded the same way as the other CRM pages (direct visits
included).

### 5.2 The Showroom page

```
Showroom   Harbor Motors, Wed 23 Dec 2026                      [Log a walk-in]
┌ Up queue ────────────────────┐ ┌ In the showroom now (2) ───────────────────┐
│ 1  Morgan Example  Available │ │ Pat Sample    Fresh       Riley   2:10 PM  │
│ 2  Avery Fictional Away      │ │ 35 minutes                    [End visit]  │
│ 3  Riley Example   With a    │ │ Lee Sample    Appointment Morgan  Tue 22 Dec│
│                    customer  │ │ since yesterday               [End visit]  │
│ Next up: Morgan Example      │ ├ Left on  [ 23 Dec 2026 ]  (5) ─────────────┤
│ [Join the queue] [Step away] │ │ Sam Sample    Be-back  Morgan  1:05 PM to  │
│ Manager: [Up] [Down] [Remove]│ │ 1:50 PM   Left without buying              │
└──────────────────────────────┘ └────────────────────────────────────────────┘
```

**Up queue panel.**
- Members in server order with position, name and status in words: "Available", "With a customer", "Away". Status is never colour alone.
- "Next up: {name}" names the member the server says an unnamed walk-in would go to (section 6). With nobody: "Nobody is available. A
  walk-in needs a named salesperson." A member who can no longer take customers at the store (disabled, or no longer working leads here)
  reads "Cannot take customers here" and is skipped; a manager can remove them.
- For the signed-in person with `lead.write` at the store, exactly the actions that apply: not a member: **Join the queue**; a member:
  **Leave the queue**, and **Step away** or **I'm back**.
- For a manager (`lead.assign`): **Move up** and **Move down** on each row (not shown at the ends) and **Remove** with a confirmation
  that names the person. After a move, focus stays on the same person's button in the new place and the change is announced.
- Empty: "Nobody is in the up queue." with Join when the person may.
- A change that is refused because the queue moved meanwhile (409 already in or not in the queue or on a move, 404 on move or remove) shows "The queue
  changed. It has been reloaded." and the fresh queue; nothing is resent by itself.

**In the showroom now.** Every open visit at the store, oldest first (the person waiting longest on top): customer name (a link to the
customer page for people with `customer.read`, plain text otherwise), up type, salesperson, arrival time, and how long ago in words from
the injected clock. A visit that arrived on an earlier day shows its date and "since yesterday" or "since {date}", so it stands out.
**End visit** for people with `lead.write`. Empty: "Nobody is in the showroom."

**Left on {day}.** The visits that arrived on the chosen store day and have ended, newest first: customer, up type, salesperson, arrival
and departure times, time in store, outcome. The day field defaults to the store's today, refuses days after today, and is the only
filter; it is kept in the area's memory for the store and person, never in the address or storage. A store with no time zone shows, in
this section only, "This store has no time zone set, so the list of earlier visits cannot be worked out. DealerDynamo sets it: contact
DealerDynamo support." The queue and "In the showroom now" still work, and no board request is made.

**Loading, errors.** Each of the three parts loads and fails on its own with Try again. A key outage (503) says the names cannot be read
right now. Losing access re-reads `/api/me` and the guard takes over.

### 5.3 Log a walk-in (dialog)

Opened from the page, or from a customer or lead page with the customer already chosen.

1. **Customer.** "Find a customer" (the picker from project 1: exact email, exact phone, or start of a last name or company) or
   "New customer": first name, last name (one of the two required, 100 characters each), phone and email (optional, checked as the
   customer forms check them). A help line under New customer: "If this person is already a customer (same email, or same phone and last
   name), the visit is logged for them." A customer who already has an open visit at this store cannot be logged again from the screen:
   the dialog says "{Name} is already in the showroom with {person} since 2:10 PM." with a link to that row (section 10, call 8).
2. **Why they are here.** Fresh, Be-back, Appointment (radio buttons, Fresh preselected). When the chosen customer has a **Sales**
   appointment at this store today that is Scheduled or Confirmed (service and delivery appointments are not walk-ins for the sales
   floor and give no hint), the dialog says "{Name} has an appointment today at 2:00 PM with {person}." and
   preselects Appointment and that salesperson; the person can change both. People without `appointment` read access through `lead.read`
   do not exist here (the appointments list needs `lead.read`, which this page already requires).
3. **Salesperson.** "Next up: {name}" (default; disabled with the explanation above when nobody is available) or "Someone else" with the
   person picker limited to people who can work leads at the store.
4. **Opportunity.** Not asked. The server joins the customer's newest open opportunity at the store or opens one. (My call: asking a
   greeter to choose an opportunity is noise; the rare customer with two open opportunities gets the newest.)

On success: the dialog closes, the page shows the visit, and a toast says "Walk-in logged for {salesperson}." (see the end of 5.5 for
the matched-customer case).

Refusals in plain words: nobody available (offer "Someone else"); the named person can no longer take customers here; the customer no
longer exists; fields. One save at a time. An unclear outcome (the project 1 rule: any 5xx except a 503 of type service-unavailable, and
network failures) says "We could not tell whether the walk-in was logged." re-reads the open visits, and keeps the dialog and what was
typed so the person can look before trying again; it never resends by itself.

### 5.4 End visit (dialog)

Names the customer and salesperson. **Outcome**: quick choices that fill the text ("Sold", "Left a deposit", "Will come back",
"Left without buying", "Went to finance", my call on the list) and a free-text field (required, 200 characters, with a counter). Saving
ends the visit. `visit-already-ended` says "Someone already ended this visit." and reloads. Unclear outcomes as above. After saving, focus
goes to the "In the showroom now" heading.

### 5.5 Starting points elsewhere

- Customer page and lead page: **Log a showroom visit** among the page actions, for people with `lead.write` at the acting store (the
  lead's own store on a lead page, the selected store on a customer page). It opens the same dialog with the customer fixed. When the
  customer already has an open visit at that store the button reads "In the showroom now" and links to the Showroom page instead.
- The customer history already shows visits (the server writes a Visit activity when a walk-in is logged); nothing changes there.

The server answers whether the typed customer was new or an existing one (section 6), so the toast after a new-customer walk-in says
either "Walk-in logged for {salesperson}." or adds "An existing customer was used: {name}." It does not guess from names.

### 5.6 Live updates

- `crm.upqueue.changed` for the store on screen re-reads the queue. `crm.showroom.visit_started` and `visit_ended` re-read the open
  visits, the day's list when it shows today, and the queue. Events for other stores are ignored. A push never closes a dialog or discards
  what is being typed; a visit that ends under an open End visit dialog shows the "already ended" line when Save is pressed or at once
  (builder's choice), never a silent close.
- **"You're up" toast**, on any CRM page: when the server's personal push says a visit was started with the signed-in person as
  salesperson (a new personal push, section 6) and they did not log it themselves: "You're up: a customer is waiting in the showroom." with a link to the Showroom page for that store. No customer name in the
  push or the toast (the push carries ids only; the name is on the page). It follows the project 1 toast rules (queue, no duplicates, no
  toast for one's own action, cleared when the person changes).
- A reconnect re-reads the page's three queries.

## 6. Server work this project includes

All additive; no rule of the queue or the visit log changes.

1. **Document the showroom operations** in the OpenAPI document with operation ids, request, response and problem shapes (the ten
   existing routes plus the two below), under the same test that pins the documented CRM operations. Regenerate the web client types.
2. **Open visits query**: `GET /api/showroom/{store}/open-visits` (`lead.read`; a store outside the person's stores is 404): every visit
   at the store with no departure, with the same row shape as the board. Capped at the 200 **newest** (so today's customers are never the
   ones cut), answered oldest first, with a flag when more exist; the page then says "Only the 200 most recent open visits are shown."
   Needs no time zone.
3. **The board at a store with no time zone** answers 409 with a new problem type `no-time-zone`, not a server error. The web does not
   call it in that case, but a direct call must not be a 500. (The dashboard's same gap stays as recorded in project 1.)
4. **Who logged it, and telling the salesperson**: `ShowroomVisitStartedEvent` gains the acting user's id (null when no person acted),
   set from the signed-in person, exactly as `LeadAssignedEvent` did in project 1; old messages without the field still read. The
   realtime handler also sends the visit's salesperson a personal push (ids only: visit, store, actor), as it does for an assigned lead.
5. **Move one person**: `POST /api/showroom/{store}/up-queue/move {userId, direction: "up" | "down", passingUserId}` (`lead.assign`; 404
   for a non-member). `passingUserId` is the neighbour the screen showed in that direction: the move happens only when that person is
   still the member's neighbour there now; otherwise nothing changes and the answer is 409 `conflict` ("The queue changed."), so a press
   made from an out-of-date screen can neither undo a walk-in nor jump someone unseen (found in the Task 1 review, 24 Dec). Same
   locking, event and answer as the other queue changes.
6. **Who is next**: each queue entry gains `canTakeCustomers` (active and holding `lead.write` at the store, the rule the walk-in uses),
   so the screen names the same person the server would pick. Additive.
7. **New or existing customer**: the walk-in answer gains `customerCreated` (false when a typed customer matched an existing one).
   Additive.
8. **Tests** for each: scoping, permissions, the cap and order, the event field and personal push, the no-zone answer, a move against a
   queue that changed, the two new answer fields, names answering "Name unavailable".

Not included (recorded as known gaps if still true at the end): an idempotency key on logging a walk-in; a server rule against a second
open visit for one customer (the screen prevents it, a race between two greeters does not); versions on visits; a per-store push group.

## 7. Permissions on screen

| Capability | Needs (at the selected store) |
|---|---|
| See Showroom: the queue, who is in the showroom, earlier days | lead.read |
| Log a walk-in, end a visit | lead.write |
| Join, leave, step away, come back (oneself) | lead.write |
| Move people in the queue, remove someone | lead.assign |
| Customer names as links | customer.read |

Controls are shown from the permission codes in `/api/me`. The server stays the authority: a control shown and then refused gets the
standard "You no longer have access to this" answer. Customer names on the board reach people with `lead.read` who lack `customer.read`,
as on lead rows (design 6.3 of project 1); no built-in role is in that position.

## 8. Rules the screens follow (existing, binding)

Everything in section 8 of the daily work design applies unchanged: typed client, `readApi` and `useAppMutation`, realtime only through the
realtime module, strict content security policy, tokens-only colours, own `src/ui` components, WCAG 2.1 AA with an axe check per state, the
injected clock and store time, words modules, "store" not "rooftop", no em dashes, dates like 23 Dec 2026 and times like 8:00 AM, made-up
people and `example.com` and 555 numbers everywhere, nothing about a person in a URL, log or storage.

And the rules project 1 established while it was built:

- Every write: one save at a time; unclear outcomes say so and re-read; nothing is resent by itself.
- Never the native `disabled` attribute on a control that can hold focus; focus is never left on the page body after a write, a reload or a
  row disappearing.
- Dialogs are held at page level and survive their row leaving the list.
- Cache keys carry the store; a store or person change resets page state and memories.
- A record is judged by its own store, never the selected one (the lead page's button uses the lead's store).

## 9. Testing and evidence

- Server: the tests in section 6.8; the documented-operations test covers the showroom routes; generated types checked.
- Web: unit tests with typed fixtures for every state of the page and both dialogs (loading, empty, each refusal, unclear outcome, each
  permission level, no time zone, an overnight visit, the queue moving under a manager's reorder), each with an axe check; the fake server
  keeps the queue's real rules (taker to the bottom, away skipped, reorder must match) so tests cannot pass against a kinder fake.
- End to end on the local stack: a manager and two salespeople at a test store. Both salespeople join; the manager moves one up; the
  greeter (the manager) logs a walk-in for a new customer with nobody named: the first salesperson's open page shows "You're up" and the
  manager's does not; the queue shows that salesperson with a customer at the bottom; the visit is ended with an outcome and appears under
  Left today; the salesperson is available again; a walk-in started from a customer page; a salesperson without `lead.assign` sees no
  manager controls. Accessibility checks at each visited state.
- Mockups on the design canvas and entries on the website's Screens pages (group "CRM: showroom") for: the page with a full floor, the
  empty page, the manager's view, the no-time-zone state, an overnight visit, Log a walk-in (find, new customer, appointment hint, nobody
  available), End visit, the "You're up" toast, and the customer page with the new button.

## 10. My calls the owner may want to overrule

1. **Anyone who works leads at the store can end any visit there**, not only its salesperson or a manager. The server allows it, and a
   visit must not be stuck because its salesperson went home.
2. **Nobody but the person themselves can join or step away.** A manager who wants someone out removes them. Adding "put Riley in the
   queue" needs a server change and a rule about consent to being queued; it can come with project 3.
3. **An unnamed walk-in with nobody available is refused**, as the server does, with the way out on screen (name someone). The
   alternative, logging a visit with no salesperson, would need a server change and leaves a customer with nobody.
4. **The appointment is not marked as showed by the walk-in.** The dialog points at today's appointment and preselects it, and the visit
   moves the opportunity to Showed, but the appointment's own status stays for its salesperson to set on the Appointments page (two
   writes in one button was a source of trouble in project 1). The dashboard's show rate therefore still depends on that second step.
5. **Outcome is free text with quick choices**, as the server stores it. Fixed outcome codes for reporting are a server change for the
   project that adds showroom figures to the dashboard.
6. **Open visits from earlier days are shown until someone ends them.** No automatic closing at midnight: an automatic outcome would be a
   guess, and the row standing out is what gets it cleaned up.
7. **No opportunity question in the dialog** (section 5.3).
8. **One open visit per customer per store, enforced on the screen only.** Logging the same person twice is almost always a mistake (two
   greeters, or a retry). The cost: a customer whose earlier visit was never ended must have it ended first, which is the clean-up call 6
   wants anyway.
9. **The walk-in log is for the sales floor.** A customer arriving for a service or delivery appointment gets no hint, and logging them
   would open or advance a sales opportunity, as the server does for any visit. A service drive belongs with the DMS.
10. **A new server operation for moving one person in the queue**, because the existing whole-order operation can silently undo a change
    made a moment earlier (section 4).

## 11. Left to the builder

- Component and file names, how the page is split, and whether the walk-in is a dialog or a side panel inside the page.
- The exact shape of the open-visits answer and the no-zone problem type, within section 6.
- Refresh intervals behind the live updates (a slow poll as a safety net is allowed), and how "minutes ago" is kept current.
- How the plan is cut and the order of tasks, as long as the server work and the documented operations come first.

## 12. As built (24 Dec 2026)

Built by the plan `docs/superpowers/plans/2026-12-23-crm-showroom.md` (Tasks 1 to 10). The owner approved this design on 23 Dec 2026 and the
plan on 24 Dec 2026; the status line at the top now points here. Earlier sections are left as they were written, except the move operation
in 4, 5.2 and 6.5, which was corrected on 24 Dec 2026 during the build. The dealer guide is `docs/operations/crm-showroom.md`. Each of
Tasks 1 to 10 was reviewed on its own, and the findings that needed code were fixed.

**The final review** of the whole branch was on 24 Dec 2026, in three areas (server and data; the web application; tests, documents and what
a public repository may hold) beside the review of Task 10. It found nothing Critical. One wave of fixes followed:

- a walk-in given up after an unclear answer no longer stops every later one for a tick;
- an ordinary toast no longer closes "You're up";
- ten older CRM handlers said a record "was read again" before any read had answered, or when it failed; they now wait for the answer, and
  otherwise say that it could not be read again;
- focus goes to the page's heading when the store on screen changes under it, on every CRM page;
- the ticks and "Show the visit" in the walk-in dialog stand beside the text that is read out, not in it;
- the 409 for a walk-in nobody can take says so truly for an empty queue too, and five tests and fakes are stricter or say more when they
  fail;
- the guides, the website and this section say plainly what is lost or not prevented.

What stays is in 12.4 to 12.7. Where the build differs from sections 3 to 9, or decides what they leave open:

### 12.1 Server (section 6)

- **6.5, a move names the neighbour.** The first version moved a person one place in the queue as it was at that moment. The review of Task 1
  showed that a press from an old screen could still undo a walk-in when its taker had not been first. So the request carries `passingUserId`,
  the neighbour the screen showed. When that person is no longer the neighbour in that direction, or there is nobody there, nothing
  changes and the answer is 409 `conflict`.
- **One schema change, though the plan expected none.** `IX_ShowroomVisit_Open`, a filtered index on
  `crm.ShowroomVisit (TenantId, RooftopId, ArrivedAt)` for visits that have not ended, in its own migration. The open visits are read by
  every open Showroom page at every visit event; without the index each read would go through all the dealership's visits. It is
  additive and can be dropped. It is built offline, so apply it at a quiet hour on a large database. Its migration comes after the last step of
  people data encryption, so a migrator run that holds that step back holds this index back too; answers are right without it, only slower.
- **The dealership is named in the showroom queries** as well as checked by row-level security. The open-visits query needs this to use its
  index (seen on SQL Server 2022); in the day's board and in the check for a person's open visit it changed nothing that was seen.
- **6.3, no time zone.** The board answers 409 `no-time-zone` when the store's zone is missing or not a known one.
- **6.4, the personal push** reuses the client method of an assigned lead, told apart by the event's type. The server sends it to the
  visit's salesperson even when they logged it themselves; the web drops that one. The event everyone at the dealership gets now carries
  who logged the visit (an id only).
- **6.7, `customerCreated`** is true for an ambiguous match, because a new customer is made and flagged as a possible duplicate.
- **6.1, documented operations.** Twelve operations, from 137 to 149 in the document. `conflict` is the answer for three different things
  (already in the queue, not in it, the queue changed), told apart by title only, so the web treats all three as "the queue changed" and
  reads again. The older whole-order `reorderUpQueue` is documented and no screen calls it.

### 12.2 Screens (sections 5 and 7)

**The page and the queue**

- **"Cannot take customers here"** takes the place of "Available". For someone Away or With a customer it stands beneath their status, so a
  manager sees both facts (5.2 did not say).
- **The Showroom page's lists are also read every 60 seconds** while the tab is visible, and when the window gets the focus. No push is sent
  when a person is disabled or loses a role, and a push can be lost. Customer and lead pages do not read the open visits every 60 seconds:
  they follow the pushes and the window's focus.
- **A push may retry a list whose first read failed**, so a part that could not be loaded can appear by itself.
- **5.6, live updates.** A visit that starts or ends has every day's list of the store read again, not only today's: a visit left open
  overnight belongs to an earlier day. Pushes are gathered for 5 seconds, 15 at most, before the lists are read.
- **"Left on {day}" lists visits by the day they began**, as the server's board does, with the line "Visits that began on this day and have
  ended." When a visit that began on another day is ended, the toast names that day. Listing by the day they left would be a server change
  (12.6).
- **Section 7, customer names as links** follow `customer.read` at any store, as on every other CRM list, not at the selected store.
- **5.4, a visit that ends under an open End visit dialog** is said at once, and only Close is left; what was typed stays to be read.
- **The outcome of logging a walk-in and of ending a visit is always said.** When the dialog has gone during its save (another store or page
  was opened), a toast says how it went and names the store. The queue's changes do not (12.7).

**Logging a walk-in (5.3)**

- **The open visits are read just before every save.** On a first try a failed read does not stop the save. After an unclear try nothing is
  sent unless the read answers.
- **Unclear tries are remembered by the page**, in memory only, for each store, until the page is left. Closing the dialog does not forget
  them. A visit that may be the earlier try's is shown, and needs a tick ("This is not the same person", or "This is a different person with
  the same name") before another save. A typed customer's email and phone are kept with the try and compared, since the server matches by
  them. A try stops asking once its visit was shown or a later save settled it. The paths that remain are in 12.7.
- **A typed customer with the name of someone already in the showroom** gets a line that does not stop the save.
- **A typed customer who turns out to be in the showroom already** is logged, and the toast adds "They already had an open visit: end one of
  the two." Preventing it needs a server rule (12.6).
- **An appointment with someone who cannot take customers here** is shown and Appointment is preselected; the salesperson is not.
- **"Log walk-in" waits for the appointment check**, so a fast press does not log an expected customer as Fresh. A check that failed does not
  hold it up.
- **"Show the visit"** is a button, not a link, so no visit id is in the address.
- The typed fields use plain state with a Zod schema, as the other CRM dialogs do, not React Hook Form as the plan's stack line says.

**Customer and lead pages (5.5)**

- "Log a showroom visit" needs `lead.read` as well as `lead.write` at the store, because the dialog reads the queue and the open visits. No
  built-in role has only one of the two.
- On a lead page the store is the lead's own (section 7 says "at the selected store"). Following "In the showroom now" from there changes the
  selected store to the lead's: the first thing on a lead page that does.
- The button shows also while the open visits load and when they cannot be read: the dialog checks before every save.
- The older "Log a visit" dialog now says "This only adds to the history." and, for people who have the control, where to log a visit of
  somebody who is here now or where to find it.

**"You're up" (5.6)**

- **It stays** until the person closes it or follows it. The other toasts go after 6 seconds. A customer is waiting, and a salesperson who
  looks away for six seconds must not miss it. It also goes when that visit ends, when the person or their access to the store changes, and
  when they leave the CRM.
- It is raised once for each visit, not once in 60 seconds. After a reconnect it is closed when a complete list of open visits no longer
  holds its visit, or the store is no longer the person's.
- Its link selects the visit's store.
- Three toasts show as a rule, four at most, and a new one takes the place of the oldest that goes by itself. Beside three that stay there is
  one more place, for one ordinary toast, so that a problem is seen; the next ordinary one replaces it (two ordinary toasts raised in the same
  instant beside three that stay: the first is neither shown nor announced, see 12.7). One that stays gives way only to a fourth that
  stays.
- **Following its link closes an open dialog**, and what was typed there is lost: the person chose to go to the customer who waits.

**In the whole application, found by this project's tests in a real browser**

- With two or more toasts over an open dialog, closing one of them closed the dialog, and what was typed was lost. The fault was older than
  this project; it is fixed in the shared dialog.
- Toasts could cover a dialog's buttons. From 1024 px wide they now stand beside an open dialog, narrower than usual. In a narrower window the
  dialog has room to scroll its buttons clear of them.
- `AdminShell.test.tsx`, outside this feature, was changed to remove an older race between the test and the page.

### 12.3 End-to-end test (section 9)

`e2e/crm-showroom.spec.ts` (11 tests, serial, one test dealer) runs against the local stack. The dealer's administrator invites a sales
manager and two salespeople, who each sign in once. Both salespeople join; the manager moves the second one up by keyboard; the manager logs a
walk-in for a new customer with nobody named. That salesperson's open page says "You're up" and stays; nobody else's does, and the personal
push is counted on all three pages: one for the salesperson, none for the two others. The other salesperson's page follows by push, not by its
60-second read. The salesperson follows the toast by keyboard, a customer who is here already is refused, nobody available asks for a
name, the visit is ended with an outcome and listed under its day, another day is typed and a day ahead refused. The customer comes back from
their own page; one, two and three toasts leave an open dialog alone at 1024 x 768; the toast of a visit that ends is the one that goes; the
manager removes a salesperson; a lead's page offers the visit. `production-build.spec.ts` has one more test: the Showroom page, both dialogs
and an ordinary toast under the API's Content Security Policy.

The last runs, on 25 Dec 2026 at 6837b67, after the fixes of the final review: the whole suite 70 passed, the production-build project 7
passed. Of what was committed after them only the toasts' fourth place (12.2) is code: the showroom test ran again with it, at 5a94979, and
passed. The rest is one picture, website text and documents.

Axe runs at 1280 and 1024 px on the states the journey visits, contrast included. Visited without a check:

- a salesperson marked away;
- the walk-in dialog for a new customer before anything is wrong;
- End visit with an outcome chosen;
- an earlier day with no visits;
- a dialog with toasts over it at 900 px.

What the journey leaves out, each covered by unit tests: "Open the showroom" selecting another store (a test dealer has one store); a visit
that ends while the browser is offline; unclear outcomes and double presses; an overnight visit; a store with no time zone; the appointment
suggestion; a move refused because the queue changed. "You're up" itself is not in the production-build test. Chromium only.

**Differs from section 9:** the salesperson called is the one the manager moved up, not the first who joined. A second walk-in is refused only
for a customer found by search.

The daily work design (its 12.3 and 12.4) says the quiet-hours branch of its end-to-end test has never run. It ran on 24 Dec 2026, after
9:00 PM Eastern, and passed. Its "book tomorrow" branch has still never run.

### 12.4 Not verified

- Azure SQL Database: whether the open-visits query uses its index there, and how long the index takes to build on a large table.
- A run across midnight or a month's end. An end-to-end run with an overnight visit.
- Announcements by a screen reader; browsers other than Chromium; Windows and macOS; phones.
- A visible scroll bar (the test browser hides it), larger text, and a toast with a long message beside a dialog.
- A window narrower than 1024 px in use: two to four toasts can cover the save button of a short dialog until somebody scrolls.
- More than one API instance: the web does not rely on their clocks agreeing, by unit tests only.
- The plan of the check for a person's open visit, seen only for a query of the same shape.
- A busy store: how many reads a Saturday's visit events cause with many pages open.

Checked since an earlier list, in a real browser: the personal push through the message broker, typing a day, Enter in both forms, the arrow
keys on the choices, and where the focus goes after each save.

### 12.5 Known gaps left on the server

- **No rule against a second open visit** for one customer at one store: the server accepts it. The screen prevents it for a customer found by
  search when the open visits can be read and theirs is among the 200 newest; otherwise, or when two people log at the same moment, or for a
  customer typed as new who is one already, there are two.
- **No idempotency key on logging a walk-in**, like the other CRM writes: a second press while the server still works on the first can log
  the visit twice.
- **Visits** have no version, and cannot be changed, deleted or reopened. The outcome is free text, so it cannot be reported on.
- **The day's list is by arrival day** (12.2).
- **The history shows "Showroom visit (BeBack)."**, the code's word instead of "Be-back": the server writes that text when the visit is logged,
  so a change would leave older entries as they are.
- **A role with `lead.assign` and without `lead.read`** would get the queue with its names back from a move, a reorder or a removal, as from
  the older operations before this project. No built-in role has the one without the other.
- **No push when a person is disabled or loses a role**; an open page learns it within a minute.
- **No push group for each store**: every signed-in user of the dealership gets the ids (no names) of showroom events at stores they cannot
  see, and the web drops them (known from project 1).
- **The dashboard** still answers a bare 500 at a store with no time zone, and its show rate does not know about walk-ins: an appointment is
  marked as showed by hand.
- **Tests:** the test that pins the open-visits plan is tied to the SQL Server image the tests use; a new image could fail it with no fault in
  the product.
- The operations' problem texts say "rooftop", as every older CRM operation does; no screen shows them.

### 12.6 Waiting for the owner

- **Two small server rules, recommended before dealers use the page.** Refuse a second open visit for the same customer at the same store,
  and accept a key made by the browser with each walk-in, so that a retry returns the first visit. Reviews of four tasks in a row found new
  ways around the screen's own checks. The two rules would close every path in 12.7 but one, and let most of the page's memory of unclear
  tries go. The one left: the same person typed as new, with no phone or email, by a second greeter; no server rule can know them.
- **Two buttons with nearly the same name.** The customer and lead pages carry "Log a visit" (a line in the history, from project 1) and "Log
  a showroom visit" (a real visit). The older dialog now says the difference. Rename it (for example "Add a past visit"), remove it, or leave
  it?
- **"Left on {day}" lists visits by the day they began.** Listing them by the day they ended needs a server change.
- **"You're up" stays until it is closed**, unlike every other toast (12.2), and exists only inside the CRM area: a salesperson who is in
  Chat or Administration when the customer arrives is not told, and one who goes there loses the note.
- **Whether a plain list of known gaps belongs in this public repository** (12.5 and 12.7). Asked for project 1 as well; no answer is recorded.
- Told to the owner, with no decision needed unless he wants another: following "In the showroom now" on a lead page changes the selected
  store; customer names are links for people with `customer.read` at any store; the fix to every dialog and toast in the application (12.2);
  the index to be applied at a quiet hour (12.1).

### 12.7 Known gaps left in the web app and its tests

**A walk-in can still be logged twice** in these ways. In the first three the toast says so afterwards ("They already had an open visit: end
one of the two."), when the open visits could be read:

- after an unclear try for a customer **chosen** by search, the dialog is closed and the same person is typed as new under another name;
- after an unclear try for a **typed** customer whom the server matched to one with another name, the greeter says of the next, unrelated
  walk-in that it is not that visit's customer, and then types the first person again;
- a customer typed as new is one who is in the showroom already;
- a second press, or a second person, comes while the server still works on the first save;
- unclear tries are not shared between the Showroom, a customer's page and a lead's page; the read before every save covers a chosen
  customer only;
- a customer found by search is in the showroom already, and the read before the first save fails: the save is sent;
- a customer found by search has an open visit older than the 200 newest: the dialog says only that the newest were checked.

The page's rules lean on two things the server does and no web test pins: a visit keeps the up type that was sent, and names its customer
"First Last".

**Other gaps**

- **Queue changes do not say how they went once the person has left:** when another store or page is opened during a move, a removal or a
  change of one's own place, a refusal or an unclear outcome is not said. "... was removed from the queue." does not name the store. The queue
  is read again on return and shows what is true.
- **Unclear tries and an unread list:** while the open visits cannot be read, a chosen customer cannot be logged because of an unclear try for
  another chosen customer. Reloading the page is the way on.
- **Older dialogs:** a toast's link followed while a dialog of the daily-work screens is saving takes the dialog away, and a refusal or
  unclear outcome is then not said. A success still is.
- **Toasts:** below 1024 px they lie over a dialog, whose buttons can be scrolled clear. While a dialog is open a toast's Close cannot be
  reached by keyboard. "You're up" does not name its store. Its link opened in another tab shows that tab's own store.
- **Customer pages:** a visit somebody else logs does not refresh the open customer's History, because the push names no customer. When a visit
  was logged and the list could not be read again, "Log a visit" may still name the button while the page shows the link.
- **Slow or lost connection:** when the open visits answer slowly or with errors, the first save waits for the retries. A first read made
  offline shows a spinner until the connection is back, as elsewhere.
- **Clock change:** on the night the clocks go back, a visit can read "1:30 AM to 1:10 AM", with the right length beside it.
- **Focus** falls to the page body when a person loses only the right to log walk-ins while the page's "Log a walk-in" button has it.
- **Tests:** the fake server has one fixed clock, so it cannot show two servers that disagree about the time. Two guards could be removed with
  no test failing, each behind another that does the same. States without an accessibility check are in 12.3.
- **Not verified:** the unit test `A_typed_name_of_someone_here_is_said_and_does_not_block` failed once, on 24 Dec 2026, while the page was still
  loading. It has passed in every run since, and the cause was not found. Four toasts at once were seen by unit tests only, not in a browser.
- **Toasts:** a "You're up" that ends and another that starts in the same instant closes the oldest though there was room (older than this
  work). A problem and another ordinary toast raised in the same instant beside three that stay: the problem is neither shown nor announced.
- **"You're up" for an ended visit:** a start event delivered again more than a minute after its visit ended raises the toast once more; it is
  closed at the next complete read of the open visits.
- **The earlier screens' "read again":** while the record is read again (up to three tries) the dialog is busy, says nothing and cannot be
  closed; on a gateway that hangs this is long.
- **"Show the visit"** in the walk-in dialog is not tied to its notice for a screen reader (`aria-describedby`).
- **The fixes themselves were reviewed once more** on 25 Dec 2026 (the whole fix range, by reproduction of the two Important findings and the
  toast rule): nothing Critical or Important; the five lines above are what it found.
